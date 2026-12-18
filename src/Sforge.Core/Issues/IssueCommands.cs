using Sforge.Core.Meeting;

namespace Sforge.Core.Issues;

/// <summary>The filters of <c>sforge issue list</c>, passed on to gh or glab (list-filters).</summary>
public sealed record IssueListOptions(
    string? Assignee,
    IReadOnlyList<string> Labels,
    string? Milestone,
    string? Search,
    int Limit = IssueListOptions.DefaultLimit)
{
    /// <summary>How many open issues a list reads when <c>--limit</c> is not given (cli-interface).</summary>
    public const int DefaultLimit = 100;
}

/// <summary>
/// <c>sforge issue list | show | create</c>: the open issues of the repository's one tracker, read live through gh
/// (github) or glab (gitlab) as <c>.sforge.json</c> sets the platform (list-source, platforms, one-tracker).
/// </summary>
public static class IssueCommands
{
    /// <summary>The open issues, each with the id of the unfinished workshop that links it (issue-task-link).</summary>
    public static Outcome List(string directory, IssueListOptions options, IProcessRunner tracker) =>
        throw new NotImplementedException();

    /// <summary>One issue with its body, state, and creation time.</summary>
    public static Outcome Show(string directory, string number, IProcessRunner tracker) =>
        throw new NotImplementedException();

    /// <summary>Creates an issue with a title and a body (create-fields); data is its number and url.</summary>
    public static Outcome Create(string directory, string title, string? body, string? bodyFile, IProcessRunner tracker) =>
        throw new NotImplementedException();
}
