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
    IReadOnlyList<CaseView> Acceptance,
    IReadOnlyList<OpenView> Open,
    ProgressView Progress);

/// <summary><c>sforge req show</c>: the req file through <see cref="ReqDocument"/>, the parser of the spec gate.</summary>
public static class ReqShow
{
    public static ReqView Build(ReqFile req, string path, ThreadMessageLookup threads) => throw new NotImplementedException();

    public static Outcome Run(string directory) => throw new NotImplementedException();
}
