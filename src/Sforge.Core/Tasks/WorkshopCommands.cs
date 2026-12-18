using Sforge.Core.Repo;

namespace Sforge.Core.Tasks;

/// <summary>Commands that run inside a workshop: phase, spec check, and progress.</summary>
public static class WorkshopCommands
{
    /// <summary>Finds the workshop that contains <paramref name="directory"/>.</summary>
    public static Workshop? Find(string directory)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return null;
        }

        var workshop = new Workshop(location.WorktreeTop);
        return workshop.IsWorkshop ? workshop : null;
    }

    internal static Outcome NotInWorkshop(string directory) =>
        Outcome.Error($"{directory} is not inside a workshop. Run this in a task worktree (sforge list shows them).");

    public static Outcome SetPhase(string directory, string phase)
    {
        var workshop = Find(directory);
        if (workshop is null)
        {
            return NotInWorkshop(directory);
        }

        var text = File.ReadAllText(workshop.ReqPath);
        var req = ReqFile.Parse(text);
        var phases = Phases.For(req.Type);
        if (!phases.Contains(phase))
        {
            return Outcome.Error($"Unknown phase '{phase}' for a {req.Type}. Use one of: {string.Join(", ", phases)}.");
        }

        // report-gate: a study reaches its report only through a passing check report, on every path.
        if (phase == Phases.Report && req.Type == TaskType.Study.ToKey()
            && ReportCheck.Run(workshop, req) is { Count: > 0 } problems)
        {
            return Outcome.Error("Phase report needs a passing sforge check report:\n- " + string.Join("\n- ", problems), new { problems });
        }

        var previous = req.Phase;
        File.WriteAllText(workshop.ReqPath, ReqDocument.SetFrontmatter(text, "phase", phase));
        return Outcome.Ok($"Phase: {previous} -> {phase}.", new { previous, phase });
    }

    public static Outcome CheckSpec(string directory)
    {
        var workshop = Find(directory);
        if (workshop is null)
        {
            return NotInWorkshop(directory);
        }

        var problems = SpecCheck.Run(ReqFile.Load(workshop.ReqPath), ReqSources.For(workshop));
        return problems.Count == 0
            ? Outcome.Ok("The spec passes the gate.", new { problems })
            : Outcome.Error("The spec does not pass the gate:\n- " + string.Join("\n- ", problems), new { problems });
    }

    /// <summary>
    /// The plugin folder: the option when given, otherwise the folder above <c>tools/</c> that holds
    /// this executable. Null when neither has <c>skills/forge</c>.
    /// </summary>
    public static string? PluginRoot(string? option)
    {
        var candidate = option;
        if (candidate is null && Environment.ProcessPath is { } exe)
        {
            var folder = Path.GetDirectoryName(exe);
            candidate = folder is not null && Path.GetFileName(folder) == "tools" ? Path.GetDirectoryName(folder) : null;
        }

        return candidate is not null && Directory.Exists(Path.Combine(candidate, "skills", "forge")) ? candidate : null;
    }

    /// <summary>Writes the type's playbook, with its shared phases expanded, into Progress.</summary>
    public static Outcome InitProgress(Workshop workshop, string pluginRoot)
    {
        var text = File.ReadAllText(workshop.ReqPath);
        var type = ReqFile.Parse(text).Type;
        var playbook = Path.Combine(pluginRoot, "skills", "forge", "playbooks", $"{type}.md");
        if (!File.Exists(playbook))
        {
            return Outcome.Error($"No playbook for type '{type}' at {playbook}.");
        }

        var steps = ProgressList.FromPlaybook(playbook);
        File.WriteAllText(workshop.ReqPath, ReqDocument.ReplaceSection(text, "Progress", ProgressList.Render(steps)));
        return Outcome.Ok($"Progress holds the {type} playbook: {steps.Count} steps.", new { steps = steps.Count });
    }

    public static Outcome InitProgress(string directory, string? pluginOption)
    {
        var workshop = Find(directory);
        if (workshop is null)
        {
            return NotInWorkshop(directory);
        }

        var plugin = PluginRoot(pluginOption);
        return plugin is null
            ? Outcome.Error("The sforge plugin folder was not found; pass --plugin <folder>.")
            : InitProgress(workshop, plugin);
    }

    /// <summary>Changes the status of one step; a step marked n/a needs a reason.</summary>
    public static Outcome SetProgress(string directory, string id, string status, string? note)
    {
        if (!ProgressList.TryParseStatus(status, out var value))
        {
            return Outcome.Error($"Unknown status '{status}'. Use done, doing, todo, or na.");
        }

        if (value == StepStatus.NotApplicable && string.IsNullOrWhiteSpace(note))
        {
            return Outcome.Error("A step marked n/a needs --note \"<reason>\"; steps are never dropped silently.");
        }

        var workshop = Find(directory);
        if (workshop is null)
        {
            return NotInWorkshop(directory);
        }

        var text = File.ReadAllText(workshop.ReqPath);
        var section = ReqDocument.Section(ReqFile.Parse(text).Body, "Progress");
        var steps = ProgressList.Parse(section?.Text ?? string.Empty);
        var index = steps.FindIndex(s => s.Id == id);
        if (index < 0)
        {
            return Outcome.Error($"No step '{id}' in Progress. Run sforge progress show to see the steps.");
        }

        var noteText = value == StepStatus.NotApplicable ? $"n/a: {note!.Trim()}" : note ?? steps[index].Note;
        steps[index] = steps[index] with { Status = value, Note = noteText };
        File.WriteAllText(workshop.ReqPath, ReqDocument.ReplaceSection(text, "Progress", ProgressList.Render(steps)));
        var next = steps.FirstOrDefault(s => s.Status is StepStatus.Todo or StepStatus.Doing);
        return Outcome.Ok($"{id}: {status}." + (next is null ? " All steps are closed." : $" Next: {next.Id} {next.Text}"),
            new { id, status, next = next?.Id });
    }

    /// <summary>Adds a step of the agent's own under a study's work step (progress-add, after-ids).</summary>
    public static Outcome AddProgress(string directory, string text, string? after)
    {
        var workshop = Find(directory);
        if (workshop is null)
        {
            return NotInWorkshop(directory);
        }

        var stepText = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        if (stepText.Length == 0)
        {
            return Outcome.Error("progress add needs the step's text: sforge progress add \"<text>\" [--after <step id>].");
        }

        var content = File.ReadAllText(workshop.ReqPath);
        var req = ReqFile.Parse(content);
        if (req.Type != TaskType.Study.ToKey())
        {
            return Outcome.Error($"progress add is only for a study; a {req.Type} keeps its playbook's steps (mark one n/a instead).");
        }

        var steps = ProgressList.Parse(ReqDocument.Section(req.Body, "Progress")?.Text ?? string.Empty);
        var (work, error) = ProgressList.PhaseStep(steps, Phases.Work);
        if (work is null)
        {
            return Outcome.Error(error!);
        }

        var workIndex = steps.IndexOf(work);
        var (start, end) = ProgressList.SubSteps(steps, workIndex);
        var subSteps = steps[start..end];

        // after-ids: the next free number under the work step; existing ids never change.
        var prefix = work.Id + ".";
        var number = 1 + subSteps
            .Select(s => s.Id.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(s.Id[prefix.Length..], out var n) ? n : 0)
            .DefaultIfEmpty(0).Max();
        var id = prefix + number.ToString(System.Globalization.CultureInfo.InvariantCulture);

        int insertAt;
        if (after is null)
        {
            insertAt = end;
        }
        else if (after == work.Id)
        {
            insertAt = start;
        }
        else
        {
            var anchor = steps.FindIndex(start, end - start, s => s.Id == after);
            if (anchor < 0)
            {
                return Outcome.Error($"--after {after}: not the work step {work.Id} or one of its sub-steps.");
            }

            insertAt = ProgressList.SubSteps(steps, anchor).End;
        }

        var placedAfter = steps[insertAt - 1].Id;
        steps.Insert(insertAt, new ProgressStep(id, 1, StepStatus.Todo, stepText, null));
        File.WriteAllText(workshop.ReqPath, ReqDocument.ReplaceSection(content, "Progress", ProgressList.Render(steps)));
        return Outcome.Ok($"Added {id} after {placedAfter}: {stepText}", new { id, after = placedAfter });
    }

    /// <summary><c>sforge check report</c>: the study's report may go to the developer (check, report-check-scope).</summary>
    public static Outcome CheckReport(string directory)
    {
        var workshop = Find(directory);
        if (workshop is null)
        {
            return NotInWorkshop(directory);
        }

        var req = ReqFile.Load(workshop.ReqPath);
        if (req.Type != TaskType.Study.ToKey())
        {
            return Outcome.Error($"check report is for a study; a {req.Type} checks its PR with sforge check pr.");
        }

        var problems = ReportCheck.Run(workshop, req);
        return problems.Count == 0
            ? Outcome.Ok("The report passes the check.", new { problems })
            : Outcome.Error("The report does not pass the check:\n- " + string.Join("\n- ", problems), new { problems });
    }

    public static Outcome ShowProgress(string directory)
    {
        var workshop = Find(directory);
        if (workshop is null)
        {
            return NotInWorkshop(directory);
        }

        var section = ReqDocument.Section(ReqFile.Load(workshop.ReqPath).Body, "Progress");
        var steps = ProgressList.Parse(section?.Text ?? string.Empty);
        var next = steps.FirstOrDefault(s => s.Status is StepStatus.Todo or StepStatus.Doing);
        var done = steps.Count(s => s.Status is StepStatus.Done or StepStatus.NotApplicable);
        return Outcome.Ok(
            $"{done}/{steps.Count} steps closed." + (next is null ? string.Empty : $" Next: {next.Id} {next.Text}"),
            new { steps, next = next?.Id });
    }
}
