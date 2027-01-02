using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>A Decisions entry as <c>sforge req show</c> prints it.</summary>
public sealed record DecisionView(
    string Name,
    string? Decision,
    string? Why,
    string? By,
    string? Evidence,
    ReqSource? Source,
    IReadOnlyDictionary<string, string> Fields);

/// <summary>
/// A Design entry as <c>sforge req show</c> prints it. <see cref="Mermaid"/> is the diagram's source, verbatim; an entry
/// with an error is shown as it is, and the spec gate reports the error.
/// </summary>
public sealed record DesignView(
    string Name,
    string? Kind,
    string? Title,
    string? Why,
    string? Flow,
    string? State,
    string? Mermaid,
    IReadOnlyDictionary<string, string> Fields);

/// <summary>An acceptance case as <c>sforge req show</c> prints it; <see cref="Steps"/> are without their numbers.</summary>
public sealed record CaseView(
    string Id,
    string? Level,
    string? Review,
    string? Given,
    IReadOnlyList<string> Steps,
    string? Evidence,
    IReadOnlyDictionary<string, string> Fields);

/// <summary>An Open entry as <c>sforge req show</c> prints it; <see cref="Options"/> are split at <c>|</c>.</summary>
public sealed record OpenView(
    string Name,
    string? Question,
    IReadOnlyList<string> Options,
    string? Recommend,
    string? Why,
    string? Evidence,
    string? After,
    ReqSource? Source,
    IReadOnlyDictionary<string, string> Fields);

/// <summary>One Progress step; <see cref="Status"/> is todo, doing, done, or na.</summary>
public sealed record StepView(string Id, int Depth, string Status, string Text, string? Note);

public sealed record ProgressView(IReadOnlyList<StepView> Steps, string? Next, int Closed, int Total);

/// <summary>The whole req file of a workshop, for the app (APP-23): it never parses the markdown itself.</summary>
public sealed record ReqView(
    string Path,
    IReadOnlyDictionary<string, string> Frontmatter,
    string Goal,
    IReadOnlyList<DecisionView> Decisions,
    IReadOnlyList<DesignView> Design,
    IReadOnlyList<CaseView> Acceptance,
    IReadOnlyList<OpenView> Open,
    ProgressView Progress);

/// <summary><c>sforge req show</c>: the req file through <see cref="ReqDocument"/>, the parser of the spec gate.</summary>
public static partial class ReqShow
{
    [GeneratedRegex(@"^\d+\.\s+")]
    private static partial Regex StepNumber();

    public static ReqView Build(ReqFile req, string path, ThreadMessageLookup threads)
    {
        IReadOnlyList<ReqEntry> Entries(string section) => ReqDocument.Section(req.Body, section)?.Entries ?? [];

        var decisions = Entries("Decisions").Select(e => new DecisionView(
            e.Name, e.Field("decision"), e.Field("why"), e.Field("by"), e.Field("evidence"),
            ReqSources.Of(e, threads), e.Fields)).ToList();

        var design = Entries("Design").Select(e => new DesignView(
            e.Name, e.Field("kind"), e.Field("title"), e.Field("why"), e.Field("flow"), e.Field("state"),
            e.Blocks.FirstOrDefault(b => b.IsMermaid)?.Content, e.Fields)).ToList();

        var cases = Entries("Acceptance").Select(e => new CaseView(
            e.Name, e.Field("level"), e.Field("review"), e.Field("given"), Steps(e.Field("steps")), e.Field("evidence"),
            e.Fields)).ToList();

        var open = Entries("Open").Select(e => new OpenView(
            e.Name, e.Field("question"), Options(e.Field("options")), e.Field("recommend"), e.Field("why"), e.Field("evidence"),
            e.Field("after"), ReqSources.Of(e, threads), e.Fields)).ToList();

        var steps = ProgressList.Parse(ReqDocument.Section(req.Body, "Progress")?.Text ?? string.Empty);
        var progress = new ProgressView(
            steps.Select(s => new StepView(s.Id, s.Depth, StatusKey(s.Status), s.Text, s.Note)).ToList(),
            steps.FirstOrDefault(s => s.Status is StepStatus.Todo or StepStatus.Doing)?.Id,
            steps.Count(s => s.Status is StepStatus.Done or StepStatus.NotApplicable),
            steps.Count);

        return new ReqView(path, req.Frontmatter, ReqDocument.Section(req.Body, "Goal")?.Content ?? string.Empty,
            decisions, design, cases, open, progress);
    }

    public static Outcome Run(string directory)
    {
        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return Outcome.Error($"{directory} is not inside a workshop. Run this in a task worktree (sforge list shows them).");
        }

        ReqFile req;
        try
        {
            req = ReqFile.Load(workshop.ReqPath);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Outcome.Error($"Cannot read {workshop.ReqPath}: {exception.Message}");
        }

        var view = Build(req, workshop.ReqPath, ReqSources.For(workshop));
        return Outcome.Ok(Summary(view), view);
    }

    /// <summary>The message for people: title, phase, counts, and the open questions.</summary>
    private static string Summary(ReqView view)
    {
        var text = new StringBuilder();
        view.Frontmatter.TryGetValue("id", out var id);
        view.Frontmatter.TryGetValue("title", out var title);
        view.Frontmatter.TryGetValue("phase", out var phase);
        text.Append(CultureInfo.InvariantCulture, $"{id}: {title} (phase {phase})\n");
        text.Append(CultureInfo.InvariantCulture,
            $"Decisions {view.Decisions.Count}, diagrams {view.Design.Count(d => d.Mermaid is not null)}, acceptance cases {view.Acceptance.Count}, open {view.Open.Count}, progress {view.Progress.Closed}/{view.Progress.Total}");
        foreach (var entry in view.Open)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n- {entry.Name}: {entry.Question}");
        }

        var broken = view.Decisions.Select(d => (d.Name, d.Source)).Concat(view.Open.Select(o => (o.Name, o.Source)))
            .Where(s => s.Source?.Problem is not null).ToList();
        foreach (var (name, source) in broken)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nBroken source of '{name}': {source!.Problem}");
        }

        return text.ToString();
    }

    /// <summary>The numbered steps without their numbers; an unnumbered line continues the step before it.</summary>
    private static List<string> Steps(string? field)
    {
        var steps = new List<string>();
        foreach (var line in (field ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var number = StepNumber().Match(line);
            if (number.Success || steps.Count == 0)
            {
                steps.Add(line[number.Length..]);
            }
            else
            {
                steps[^1] += " " + line;
            }
        }

        return steps;
    }

    private static List<string> Options(string? field) =>
        (field ?? string.Empty).Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string StatusKey(StepStatus status) => status switch
    {
        StepStatus.Done => "done",
        StepStatus.Doing => "doing",
        StepStatus.NotApplicable => "na",
        _ => "todo",
    };
}
