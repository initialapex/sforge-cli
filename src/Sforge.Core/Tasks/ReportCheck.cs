namespace Sforge.Core.Tasks;

/// <summary>
/// <c>sforge check report</c> (check, report-check-scope): a study's report may go to the developer when every step
/// before the report step is closed, and <c>.sforge/report.html</c> has a kind, a summary, and findings that each
/// carry a severity and evidence.
/// </summary>
public static class ReportCheck
{
    public const string FileName = "report.html";

    public static IReadOnlyList<string> Kinds { get; } = ["review", "analysis", "investigation"];

    public static IReadOnlyList<string> Severities { get; } = ["high", "medium", "low", "info"];

    public static IReadOnlyList<string> EvidenceKinds { get; } = ["file", "command", "link"];

    /// <summary>The report of <paramref name="workshop"/>, written by the agent and never committed.</summary>
    public static string PathOf(Workshop workshop) => Path.Combine(workshop.LocalFolder, FileName);

    /// <summary>The report's path as the agent writes it, relative to the worktree.</summary>
    public static string RelativePath => $"{Workshop.LocalFolderName}/{FileName}";

    /// <summary>Returns the problems; an empty list means the report passes.</summary>
    public static IReadOnlyList<string> Run(Workshop workshop, ReqFile req)
    {
        var problems = new List<string>();
        var steps = ProgressList.Parse(ReqDocument.Section(req.Body, "Progress")?.Text ?? string.Empty);
        var (report, error) = ProgressList.PhaseStep(steps, Phases.Report);
        if (report is null)
        {
            problems.Add(error!);
        }
        else
        {
            foreach (var step in steps.Take(steps.IndexOf(report)).Where(s => s.Status is StepStatus.Todo or StepStatus.Doing))
            {
                problems.Add($"Step {step.Id} is still {(step.Status == StepStatus.Doing ? "doing" : "todo")}: mark it done, or na with a note, before the report.");
            }
        }

        var path = PathOf(workshop);
        if (!File.Exists(path))
        {
            problems.Add($"{RelativePath} does not exist: write the report from the template.");
            return problems;
        }

        var html = ReportHtml.WithoutComments(File.ReadAllText(path));
        if (!ReportHtml.ElementsWith(html, "data-report-kind").Any(e => Kinds.Contains(e.Attribute("data-report-kind"))))
        {
            problems.Add($"{RelativePath} needs data-report-kind {string.Join(", ", Kinds)}.");
        }

        if (!ReportHtml.ElementsWith(html, "data-summary").Any(e => e.Text.Length > 0))
        {
            problems.Add($"{RelativePath} needs a data-summary section with text.");
        }

        var number = 0;
        foreach (var finding in ReportHtml.ElementsWith(html, "data-finding"))
        {
            number++;
            var name = finding.Attribute("data-finding") is { Length: > 0 } id ? id : $"#{number} (no id)";
            var severity = finding.Attribute("data-severity");
            if (severity is null || !Severities.Contains(severity))
            {
                var has = severity is null ? "none" : $"'{severity}'";
                problems.Add($"Finding {name} needs data-severity {string.Join(", ", Severities)} (has {has}).");
            }

            if (!ReportHtml.ElementsWith(finding.Inner, "data-evidence").Any(e => EvidenceKinds.Contains(e.Attribute("data-evidence"))))
            {
                problems.Add($"Finding {name} needs an evidence block inside it (data-evidence {string.Join(", ", EvidenceKinds)}).");
            }
        }

        return problems;
    }

    /// <summary>True when the report has a <c>data-close-summary</c> section with text (study-close).</summary>
    public static bool HasCloseSummary(Workshop workshop)
    {
        var path = PathOf(workshop);
        return File.Exists(path)
            && ReportHtml.ElementsWith(ReportHtml.WithoutComments(File.ReadAllText(path)), "data-close-summary").Any(e => e.Text.Length > 0);
    }
}
