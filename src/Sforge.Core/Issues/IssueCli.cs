using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sforge.Core.Meeting;
using Sforge.Core.Setup;

namespace Sforge.Core.Issues;

/// <summary>
/// The issue commands of one platform's tool: the arguments of each call and how its JSON maps to
/// <see cref="TrackerIssue"/>. Running them is <see cref="IssueTracker"/>'s job.
/// </summary>
internal abstract partial class IssueCli
{
    /// <summary>The tool of <paramref name="platform"/>; null when the platform has no issue tracker.</summary>
    public static IssueCli? For(string platform) => platform switch
    {
        "github" => new GhIssueCli(),
        "gitlab" => new GlabIssueCli(),
        _ => null,
    };

    public abstract string Platform { get; }

    public abstract HostTool Tool { get; }

    /// <summary>Arguments added to every issue call to name the repository of the configured remote.</summary>
    public abstract IReadOnlyList<string> RepoArguments(string remoteUrl, string host);

    public abstract IReadOnlyList<string> List(IssueListOptions options);

    public abstract IReadOnlyList<string> View(int number);

    /// <summary>A view of the issue that holds at least its state.</summary>
    public abstract IReadOnlyList<string> ViewState(int number);

    /// <summary>Creates an issue; <paramref name="bodyFile"/> is a full path that exists.</summary>
    public abstract IReadOnlyList<string> Create(string title, string? body, string? bodyFile);

    /// <summary>The calls, in order, that close an open issue with <paramref name="comment"/>.</summary>
    public abstract IReadOnlyList<IReadOnlyList<string>> Close(int number, string comment);

    public abstract IReadOnlyList<string> AuthStatus(string host);

    /// <summary>Whether <paramref name="status"/>, the answer of <see cref="AuthStatus"/>, shows a login to <paramref name="host"/>.</summary>
    public abstract bool IsLoggedIn(ProcessResult status, string host);

    /// <summary>Whether a failed call alone shows that the tool is not logged in.</summary>
    public virtual bool MeansNotLoggedIn(ProcessResult failed) => false;

    protected abstract TrackerIssue Parse(JsonObject issue);

    public IReadOnlyList<TrackerIssue> ParseList(string json) =>
        [.. (JsonNode.Parse(json) ?? new JsonArray()).AsArray().Select(node => Parse(Object(node)))];

    public TrackerIssue ParseOne(string json) => Parse(Object(JsonNode.Parse(json)));

    /// <summary>The state (open or closed) in the JSON of <see cref="ViewState"/>.</summary>
    public static string StateOf(string json) => State(Object(JsonNode.Parse(json))["state"]);

    private static JsonObject Object(JsonNode? node) => node?.AsObject() ?? throw new FormatException("the answer is not an issue object");

    protected static int Number(JsonNode? node) => node?.GetValue<int>() ?? throw new FormatException("an issue has no number");

    /// <summary>The URL of the issue that a create call printed (gh prints only the URL, glab a summary with it); null when none.</summary>
    public static string? CreatedUrl(string output) =>
        IssueUrl().Matches(output).LastOrDefault()?.Value;

    [GeneratedRegex(@"https?://\S+/issues/\d+")]
    private static partial Regex IssueUrl();

    protected static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The names of a list whose items are strings or objects with <paramref name="property"/>.</summary>
    protected static IReadOnlyList<string> Names(JsonNode? node, string property) =>
        node is JsonArray array
            ? [.. array.Select(item => item is JsonObject named ? Text(named[property]) : Text(item)).OfType<string>()]
            : [];

    protected static DateTimeOffset? Time(JsonNode? node) =>
        DateTimeOffset.TryParse(Text(node), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    /// <summary>gh says OPEN and CLOSED, glab opened and closed: both become open or closed.</summary>
    protected static string State(JsonNode? node) =>
        Text(node)?.ToLowerInvariant() switch
        {
            "open" or "opened" => "open",
            { } other => other,
            null => string.Empty,
        };
}

/// <summary>gh: issues of github.com or GitHub Enterprise, for the repository named with <c>--repo HOST/OWNER/REPO</c>.</summary>
internal sealed partial class GhIssueCli : IssueCli
{
    private const string ListFields = "number,title,url,labels,assignees,milestone,author,updatedAt";
    private const string ViewFields = ListFields + ",body,state,createdAt";

    // gh's exit code when it needs a login.
    private const int AuthenticationRequired = 4;

    public override string Platform => "github";

    public override HostTool Tool => HostTool.GitHub;

    // https://host/owner/repo(.git), ssh://git@host:22/owner/repo(.git), git@host:owner/repo(.git).
    [GeneratedRegex(@"^(?:[a-z+]+://)?(?:[^@/]+@)?[^/:]+(?::\d+)?[:/](?<path>[^/\\:][^\\:]*?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex RepoPath();

    public override IReadOnlyList<string> RepoArguments(string remoteUrl, string host) =>
        RepoPath().Match(remoteUrl.Trim()) is { Success: true } match && match.Groups["path"].Value.Split('/').Length == 2
            ? ["--repo", $"{host}/{match.Groups["path"].Value}"]
            : [];

    public override IReadOnlyList<string> List(IssueListOptions options)
    {
        var arguments = new List<string>
        {
            "issue", "list", "--state", "open", "--limit", options.Limit.ToString(CultureInfo.InvariantCulture), "--json", ListFields,
        };
        Filters(arguments, options);
        return arguments;
    }

    public override IReadOnlyList<string> View(int number) => ["issue", "view", Argument(number), "--json", ViewFields];

    public override IReadOnlyList<string> ViewState(int number) => ["issue", "view", Argument(number), "--json", "state"];

    // Without a terminal gh needs a body, so an issue without one gets an empty body.
    public override IReadOnlyList<string> Create(string title, string? body, string? bodyFile) =>
        bodyFile is null ? ["issue", "create", "--title", title, "--body", body ?? string.Empty] : ["issue", "create", "--title", title, "--body-file", bodyFile];

    public override IReadOnlyList<IReadOnlyList<string>> Close(int number, string comment) =>
        [["issue", "close", Argument(number), "--comment", comment]];

    public override IReadOnlyList<string> AuthStatus(string host) => ["auth", "status", "--hostname", host];

    public override bool IsLoggedIn(ProcessResult status, string host) => status.ExitCode == 0 || status.TimedOut;

    public override bool MeansNotLoggedIn(ProcessResult failed) => failed.ExitCode == AuthenticationRequired;

    protected override TrackerIssue Parse(JsonObject issue) => new(
        Number(issue["number"]),
        Text(issue["title"]) ?? string.Empty,
        Text(issue["url"]) ?? string.Empty,
        Names(issue["labels"], "name"),
        Names(issue["assignees"], "login"),
        Text(issue["milestone"]?["title"]),
        Text(issue["author"]?["login"]),
        Time(issue["updatedAt"]),
        Text(issue["body"]) ?? string.Empty,
        State(issue["state"]),
        Time(issue["createdAt"]));

    internal static string Argument(int number) => number.ToString(CultureInfo.InvariantCulture);

    /// <summary>The list filters (list-filters), with the option names gh and glab share.</summary>
    internal static void Filters(List<string> arguments, IssueListOptions options)
    {
        if (options.Assignee is { } assignee)
        {
            arguments.AddRange(["--assignee", assignee]);
        }

        foreach (var label in options.Labels)
        {
            arguments.AddRange(["--label", label]);
        }

        if (options.Milestone is { } milestone)
        {
            arguments.AddRange(["--milestone", milestone]);
        }

        if (options.Search is { } search)
        {
            arguments.AddRange(["--search", search]);
        }
    }
}

/// <summary>
/// glab: issues of gitlab.com or a self-hosted GitLab, in the GitLab API's JSON (iid is the number, web_url the url).
/// glab finds the project from the git remotes of the main checkout (not verified locally: gitlab-verify).
/// </summary>
internal sealed class GlabIssueCli : IssueCli
{
    public override string Platform => "gitlab";

    public override HostTool Tool => HostTool.GitLab;

    public override IReadOnlyList<string> RepoArguments(string remoteUrl, string host) => [];

    public override IReadOnlyList<string> List(IssueListOptions options)
    {
        // glab lists open issues unless told otherwise.
        var arguments = new List<string>
        {
            "issue", "list", "--output", "json", "--per-page", options.Limit.ToString(CultureInfo.InvariantCulture),
        };
        GhIssueCli.Filters(arguments, options);
        return arguments;
    }

    public override IReadOnlyList<string> View(int number) => ["issue", "view", GhIssueCli.Argument(number), "--output", "json"];

    public override IReadOnlyList<string> ViewState(int number) => View(number);

    public override IReadOnlyList<string> Create(string title, string? body, string? bodyFile) =>
        ["issue", "create", "--title", title, "--description", bodyFile is null ? body ?? string.Empty : File.ReadAllText(bodyFile), "--yes"];

    public override IReadOnlyList<IReadOnlyList<string>> Close(int number, string comment) =>
        [["issue", "note", GhIssueCli.Argument(number), "--message", comment], ["issue", "close", GhIssueCli.Argument(number)]];

    public override IReadOnlyList<string> AuthStatus(string host) => ["auth", "status"];

    // glab prints the status to standard error.
    public override bool IsLoggedIn(ProcessResult status, string host) =>
        status.TimedOut || PlatformDetector.GlabHosts(string.Join("\n", status.Output.Select(IssueTracker.WithoutStream))).Contains(host);

    protected override TrackerIssue Parse(JsonObject issue) => new(
        Number(issue["iid"]),
        Text(issue["title"]) ?? string.Empty,
        Text(issue["web_url"]) ?? string.Empty,
        Names(issue["labels"], "name"),
        Names(issue["assignees"], "username"),
        Text(issue["milestone"]?["title"]),
        Text(issue["author"]?["username"]),
        Time(issue["updated_at"]),
        Text(issue["description"]) ?? string.Empty,
        State(issue["state"]),
        Time(issue["created_at"]));
}
