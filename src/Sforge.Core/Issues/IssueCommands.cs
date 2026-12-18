using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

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
    /// <summary>The frontmatter key of the req file that links a task to its issue (issue-to-task).</summary>
    public const string ReqKey = "issue";

    /// <summary>The open issues, each with the id of the unfinished workshop that links it (issue-task-link).</summary>
    public static Outcome List(string directory, IssueListOptions options, IProcessRunner tracker)
    {
        var (open, error) = IssueTracker.Open(directory, tracker);
        if (open is null)
        {
            return error!;
        }

        var (issues, failed) = open.Read("Listing the open issues", open.Cli.List(options), open.Cli.ParseList);
        if (issues is null)
        {
            return failed!;
        }

        var linked = LinkedWorkshops(open.MainRoot);
        var items = issues.Select(i => i.ToListItem(linked.GetValueOrDefault(i.Url))).ToList();
        var lines = items.Select(i =>
            $"#{i.Number}  {i.Title}" +
            (i.Labels.Count > 0 ? $"  [{string.Join(", ", i.Labels)}]" : string.Empty) +
            (i.Workshop is null ? string.Empty : $"  (workshop {i.Workshop})"));
        return Outcome.Ok(items.Count == 0 ? "No open issues." : string.Join("\n", lines), new IssueList(open.Cli.Platform, items));
    }

    /// <summary>One issue with its body, state, and creation time.</summary>
    public static Outcome Show(string directory, string number, IProcessRunner tracker)
    {
        var (issue, error, mainRoot) = Read(directory, number, tracker);
        if (issue is null)
        {
            return error!;
        }

        var details = issue.ToDetails(LinkedWorkshops(mainRoot!).GetValueOrDefault(issue.Url));
        return Outcome.Ok($"#{details.Number} {details.Title} ({details.State})\n{details.Url}\n\n{details.Body}".TrimEnd(), details);
    }

    /// <summary>Creates an issue with a title and a body (create-fields); data is its number and url.</summary>
    public static Outcome Create(string directory, string title, string? body, string? bodyFile, IProcessRunner tracker)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Outcome.Error("An issue needs a title: --title \"<text>\".");
        }

        var file = bodyFile is null ? null : Path.GetFullPath(bodyFile, directory);
        if (file is not null && !File.Exists(file))
        {
            return Outcome.Error($"The body file {file} does not exist.");
        }

        var (open, error) = IssueTracker.Open(directory, tracker);
        if (open is null)
        {
            return error!;
        }

        var reply = open.Run("Creating the issue", open.Cli.Create(title.Trim(), body, file));
        if (reply.Error is { } failed)
        {
            return Outcome.Error(failed);
        }

        if (IssueCli.CreatedUrl(reply.Output) is not { } url || IssueNumber.FromUrl(url) is not { } created)
        {
            return Outcome.Error($"{open.Cli.Tool.Name} created the issue but printed no issue URL: {reply.Output.Trim()}");
        }

        return Outcome.Ok($"Created issue #{created}: {url}", new CreatedIssue(created, url));
    }

    /// <summary>
    /// Reads issue <paramref name="number"/> of the repository around <paramref name="directory"/> (start --issue),
    /// or the reason it cannot. Also returns the main checkout.
    /// </summary>
    internal static (TrackerIssue? Issue, Outcome? Error, string? MainRoot) Read(string directory, string number, IProcessRunner tracker)
    {
        if (!IssueNumber.TryParse(number, out var parsed))
        {
            return (null, Outcome.Error($"'{number}' is not an issue number."), null);
        }

        var (open, error) = IssueTracker.Open(directory, tracker);
        if (open is null)
        {
            return (null, error, null);
        }

        var (issue, failed) = open.Read($"Reading issue #{parsed}", open.Cli.View(parsed), open.Cli.ParseOne);
        return (issue, failed, open.MainRoot);
    }

    /// <summary>
    /// issue-close: closes the issue a merged task linked, with a comment that names the merged
    /// <paramref name="pullRequest"/>; an issue that is already closed is left alone. Never fails: the answer is a
    /// sentence for the close message.
    /// </summary>
    internal static string CloseLinked(string mainRoot, string issueUrl, string? pullRequest, string branch, IProcessRunner tracker)
    {
        if (IssueNumber.FromUrl(issueUrl) is not { } number)
        {
            return $"The linked issue {issueUrl} has no number at its end, so it was not closed.";
        }

        var (open, error) = IssueTracker.Open(mainRoot, tracker);
        if (open is null)
        {
            return NotClosed(number, error!.Message);
        }

        var state = open.Run($"Reading issue #{number}", open.Cli.ViewState(number));
        if (state.Error is { } failed)
        {
            return NotClosed(number, failed);
        }

        try
        {
            if (IssueCli.StateOf(state.Output) == "closed")
            {
                return $"Issue #{number} was already closed.";
            }
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return NotClosed(number, $"{open.Cli.Tool.Name} answered with a state that sforge does not understand ({exception.Message}).");
        }

        var comment = pullRequest is null ? $"Merged: {branch}." : $"Merged in {pullRequest}";
        foreach (var call in open.Cli.Close(number, comment))
        {
            if (open.Run($"Closing issue #{number}", call).Error is { } closeFailed)
            {
                return NotClosed(number, closeFailed);
            }
        }

        return $"Closed issue #{number}.";

        static string NotClosed(int number, string why) => $"Issue #{number} was not closed: {why}";
    }

    /// <summary>The issue URLs that unfinished workshops link, with the workshop id (issue-task-link).</summary>
    private static Dictionary<string, string> LinkedWorkshops(string mainRoot)
    {
        var linked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var workshop in TaskService.FindWorkshops(mainRoot))
        {
            if (ReqFile.Load(new Workshop(workshop.Path).ReqPath).Get(ReqKey) is { Length: > 0 } url)
            {
                linked.TryAdd(url, workshop.Id);
            }
        }

        return linked;
    }}
