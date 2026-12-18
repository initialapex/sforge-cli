using System.Text.RegularExpressions;

namespace Sforge.Core.Issues;

/// <summary>
/// One issue as gh or glab report it, in the fields both platforms have (cli-interface). <see cref="State"/> is
/// open or closed.
/// </summary>
internal sealed record TrackerIssue(
    int Number,
    string Title,
    string Url,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Assignees,
    string? Milestone,
    string? Author,
    DateTimeOffset? UpdatedAt,
    string Body,
    string State,
    DateTimeOffset? CreatedAt)
{
    public IssueListItem ToListItem(string? workshop) =>
        new(Number, Title, Url, Labels, Assignees, Milestone, Author, UpdatedAt, workshop);

    public IssueDetails ToDetails(string? workshop) =>
        new(Number, Title, Url, Labels, Assignees, Milestone, Author, UpdatedAt, workshop, Body, State, CreatedAt);
}

/// <summary>
/// An open issue in <c>sforge issue list</c>: labels by name, assignees and author by login (GitLab: username),
/// the milestone by title, and the id of the unfinished workshop that links it (issue-task-link).
/// </summary>
public sealed record IssueListItem(
    int Number,
    string Title,
    string Url,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Assignees,
    string? Milestone,
    string? Author,
    DateTimeOffset? UpdatedAt,
    string? Workshop);

/// <summary>The data of <c>sforge issue list</c>.</summary>
public sealed record IssueList(string Platform, IReadOnlyList<IssueListItem> Issues);

/// <summary><c>sforge issue show</c>: the list fields plus the body, the state (open or closed), and the creation time.</summary>
public sealed record IssueDetails(
    int Number,
    string Title,
    string Url,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Assignees,
    string? Milestone,
    string? Author,
    DateTimeOffset? UpdatedAt,
    string? Workshop,
    string Body,
    string State,
    DateTimeOffset? CreatedAt);

/// <summary>The data of <c>sforge issue create</c>.</summary>
public sealed record CreatedIssue(int Number, string Url);

/// <summary>Issue numbers as the developer types them and as issue URLs carry them.</summary>
public static partial class IssueNumber
{
    [GeneratedRegex(@"/issues/(\d+)/?$")]
    private static partial Regex UrlNumber();

    /// <summary>A positive issue number, with or without a leading #.</summary>
    public static bool TryParse(string? text, out int number)
    {
        number = 0;
        var digits = text?.Trim().TrimStart('#');
        return !string.IsNullOrEmpty(digits) && digits.All(char.IsAsciiDigit)
            && int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out number) && number > 0;
    }

    /// <summary>
    /// The number at the end of an issue URL (GitHub <c>/issues/12</c>, GitLab <c>/-/issues/12</c>); null when the
    /// URL has none.
    /// </summary>
    public static int? FromUrl(string? url) =>
        url is not null && UrlNumber().Match(url.Trim()) is { Success: true } match
            && int.TryParse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
}
