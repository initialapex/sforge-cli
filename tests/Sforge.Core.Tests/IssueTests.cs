using System.Text.Json.Nodes;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary><c>sforge issue list | show | create</c> against a faked gh or glab (issue.*).</summary>
public sealed class IssueTests : IDisposable
{
    private const string Issue12Url = "https://github.com/o/r/issues/12";
    private const string Issue13Url = "https://github.com/o/r/issues/13";

    // gh issue list --json output (gh 2.102.0 form, see the cli-interface decision): issue 12 has a label, an
    // assignee, and a milestone; issue 13 has none.
    private const string GhList =
        """
        [{"assignees":[{"id":"U1","login":"amy","name":"Amy"}],"author":{"id":"U2","is_bot":false,"login":"bob","name":"Bob"},"labels":[{"id":"L1","name":"bug","description":"Something isn't working","color":"d73a4a"}],"milestone":{"number":1,"title":"v1","description":"","dueOn":null},"number":12,"state":"OPEN","title":"Crash on reconnect","updatedAt":"2026-12-17T03:43:09Z","url":"https://github.com/o/r/issues/12"},{"assignees":[],"author":{"id":"U3","is_bot":false,"login":"cat","name":"Cat"},"labels":[],"milestone":null,"number":13,"state":"OPEN","title":"Typo in help","updatedAt":"2026-12-16T01:00:00Z","url":"https://github.com/o/r/issues/13"}]
        """;

    private const string GhView12 =
        """
        {"assignees":[{"id":"U1","login":"amy","name":"Amy"}],"author":{"id":"U2","is_bot":false,"login":"bob","name":"Bob"},"body":"Steps:\n1. Unplug the device.","createdAt":"2026-12-15T08:00:00Z","labels":[{"id":"L1","name":"bug","description":"","color":"d73a4a"}],"milestone":{"number":1,"title":"v1","description":"","dueOn":null},"number":12,"state":"OPEN","title":"Crash on reconnect","updatedAt":"2026-12-17T03:43:09Z","url":"https://github.com/o/r/issues/12"}
        """;

    // glab issue list --output json (the GitLab API issue form): iid is the number, web_url the url.
    private const string GlabList =
        """
        [{"id":555,"iid":12,"project_id":7,"title":"Crash on reconnect","description":"Steps","state":"opened","created_at":"2026-12-15T08:00:00.000Z","updated_at":"2026-12-17T03:43:09.000Z","labels":["bug"],"milestone":{"id":1,"iid":1,"title":"v1"},"assignees":[{"id":1,"username":"amy","name":"Amy"}],"author":{"id":2,"username":"bob","name":"Bob"},"web_url":"https://gitlab.example.com/g/p/-/issues/12"},{"id":556,"iid":13,"project_id":7,"title":"Typo in help","description":"","state":"opened","created_at":"2026-12-14T08:00:00.000Z","updated_at":"2026-12-16T01:00:00.000Z","labels":[],"milestone":null,"assignees":[],"author":{"id":3,"username":"cat","name":"Cat"},"web_url":"https://gitlab.example.com/g/p/-/issues/13"}]
        """;

    private readonly IssueRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    private static JsonObject IssueOf(JsonObject result, int number) =>
        result["data"]!["issues"]!.AsArray().Select(i => i!.AsObject()).Single(i => i["number"]!.GetValue<int>() == number);

    private static List<string> Strings(JsonNode? node) => [.. node!.AsArray().Select(n => n!.GetValue<string>())];

    private static DateTimeOffset Time(JsonNode? node) => DateTimeOffset.Parse(node!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);

    private static void AssertFailed(JsonObject result) =>
        Assert.True(result["exitCode"]!.GetValue<int>() == 1, $"Expected exit code 1: {result.ToJsonString()}");

    private static void AssertOk(JsonObject result) =>
        Assert.True(result["exitCode"]!.GetValue<int>() == 0, $"Expected exit code 0: {result.ToJsonString()}");

    [Fact]
    [Trait("AC", "issue.list")]
    public void List_ReadsTheOpenIssuesThroughGh_WithTheAgreedFields()
    {
        _repo.Tracker.Answer("gh issue list", 0, GhList);

        var result = _repo.Json("issue", "list");

        AssertOk(result);
        var call = Assert.Single(_repo.Tracker.CallsOf("gh", "issue", "list"));
        Assert.Equal(["open"], FakeTracker.Values(call, "--state"));
        Assert.Equal(["100"], FakeTracker.Values(call, "--limit"));
        Assert.Equal("github", result["data"]!["platform"]!.GetValue<string>());
        Assert.Equal(2, result["data"]!["issues"]!.AsArray().Count);

        var issue = IssueOf(result, 12);
        Assert.Equal("Crash on reconnect", issue["title"]!.GetValue<string>());
        Assert.Equal(Issue12Url, issue["url"]!.GetValue<string>());
        Assert.Equal(["bug"], Strings(issue["labels"]));
        Assert.Equal(["amy"], Strings(issue["assignees"]));
        Assert.Equal("v1", issue["milestone"]!.GetValue<string>());
        Assert.Equal("bob", issue["author"]!.GetValue<string>());
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 3, 43, 9, TimeSpan.Zero), Time(issue["updatedAt"]));
        Assert.True(issue.ContainsKey("workshop"), "An issue has no workshop field.");

        var bare = IssueOf(result, 13);
        Assert.Empty(Strings(bare["labels"]));
        Assert.Empty(Strings(bare["assignees"]));
        Assert.Null(bare["milestone"]);
        Assert.Equal(Issue13Url, bare["url"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "issue.list-filters")]
    public void List_PassesEveryFilterOnToGh()
    {
        _repo.Tracker.Answer("gh issue list", 0, "[]");

        var result = _repo.Json("issue", "list", "--assignee", "@me", "--label", "bug", "--label", "ui",
            "--milestone", "v1", "--search", "crash", "--limit", "5");

        AssertOk(result);
        var call = Assert.Single(_repo.Tracker.CallsOf("gh", "issue", "list"));
        Assert.Equal(["@me"], FakeTracker.Values(call, "--assignee"));
        Assert.Equal(["bug", "ui"], FakeTracker.Values(call, "--label").Order().ToList());
        Assert.Equal(["v1"], FakeTracker.Values(call, "--milestone"));
        Assert.Equal(["crash"], FakeTracker.Values(call, "--search"));
        Assert.Equal(["5"], FakeTracker.Values(call, "--limit"));
        Assert.Empty(result["data"]!["issues"]!.AsArray());
    }

    [Fact]
    [Trait("AC", "issue.list-workshop")]
    public void List_NamesTheUnfinishedWorkshopThatLinksAnIssue()
    {
        // start fetches from origin, so origin is a local bare repository here, never github.com.
        using var repo = new IssueRepo(remoteUrl: null);
        TaskService.Start(new StartOptions(repo.Repo.Root, "fix", "reconnect", "Crash on reconnect", null, DateTimeOffset.Now));
        var worktree = TaskService.FindWorkshops(repo.Repo.Root).Single().Path;
        IssueRepo.LinkIssue(worktree, Issue12Url);
        repo.Tracker.Answer("gh issue list", 0, GhList);

        var result = repo.Json("issue", "list");

        AssertOk(result);
        Assert.Equal(Path.GetFileName(worktree), IssueOf(result, 12)["workshop"]!.GetValue<string>());
        Assert.Null(IssueOf(result, 13)["workshop"]);
    }

    [Fact]
    [Trait("AC", "issue.list-gitlab")]
    public void List_OnGitLab_ReadsGlab_IntoTheSameFields()
    {
        _repo.Repo.Git.Run("remote", "set-url", "origin", "https://gitlab.example.com/g/p.git");
        _repo.SetPlatform("gitlab");
        _repo.Tracker.Answer("glab issue list", 0, GlabList);

        var result = _repo.Json("issue", "list", "--label", "bug");

        AssertOk(result);
        Assert.Empty(_repo.Tracker.CallsOf("gh"));
        var call = Assert.Single(_repo.Tracker.CallsOf("glab", "issue", "list"));
        Assert.Equal(["bug"], FakeTracker.Values(call, "--label"));
        Assert.Equal("gitlab", result["data"]!["platform"]!.GetValue<string>());

        var issue = IssueOf(result, 12);
        Assert.Equal("Crash on reconnect", issue["title"]!.GetValue<string>());
        Assert.Equal("https://gitlab.example.com/g/p/-/issues/12", issue["url"]!.GetValue<string>());
        Assert.Equal(["bug"], Strings(issue["labels"]));
        Assert.Equal(["amy"], Strings(issue["assignees"]));
        Assert.Equal("v1", issue["milestone"]!.GetValue<string>());
        Assert.Equal("bob", issue["author"]!.GetValue<string>());
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 3, 43, 9, TimeSpan.Zero), Time(issue["updatedAt"]));
        Assert.Null(IssueOf(result, 13)["milestone"]);
    }

    [Theory]
    [Trait("AC", "issue.no-tracker")]
    [InlineData("none")]
    [InlineData("unknown")]
    public void List_WithoutATracker_FailsAndRunsNoTool(string platform)
    {
        _repo.SetPlatform(platform);

        var result = _repo.Json("issue", "list");

        AssertFailed(result);
        Assert.Contains("platform", result["message"]!.GetValue<string>());
        Assert.Contains(".sforge.json", result["message"]!.GetValue<string>());
        Assert.DoesNotContain(_repo.Tracker.Calls, c => c[0] is "gh" or "glab");
    }

    [Fact]
    [Trait("AC", "issue.tool-unavailable")]
    public void List_WhenGhCannotStart_SaysGhIsNotInstalled()
    {
        // No answer for gh at all: every gh call fails to start, as when gh is not on PATH.
        var tracker = new FakeTracker();
        var stdout = new StringWriter();
        var code = Cli.Program.Run(["issue", "list", "--json"], new StringReader(string.Empty), stdout, new StringWriter(), _repo.Repo.Root, tracker);
        var result = JsonNode.Parse(stdout.ToString())!.AsObject();

        Assert.Equal(1, code);
        AssertFailed(result);
        Assert.Contains("gh is not installed", result["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "issue.tool-unavailable")]
    public void List_WhenGhIsNotLoggedIn_GivesTheLoginCommand()
    {
        _repo.Tracker.Answer("gh issue list", 4, "stderr: To get started with GitHub CLI, please run:  gh auth login");
        _repo.Tracker.Answer("gh auth status", 1, "stderr: You are not logged into any GitHub hosts. To log in, run: gh auth login");

        var result = _repo.Json("issue", "list");

        AssertFailed(result);
        Assert.Contains("gh auth login --hostname github.com", result["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "issue.show")]
    public void Show_ReturnsTheListFieldsWithBodyStateAndCreationTime()
    {
        _repo.Tracker.Answer("gh issue view 12", 0, GhView12);

        var result = _repo.Json("issue", "show", "12");

        AssertOk(result);
        Assert.Single(_repo.Tracker.CallsOf("gh", "issue", "view", "12"));
        var data = result["data"]!.AsObject();
        Assert.Equal(12, data["number"]!.GetValue<int>());
        Assert.Equal("Crash on reconnect", data["title"]!.GetValue<string>());
        Assert.Equal(Issue12Url, data["url"]!.GetValue<string>());
        Assert.Equal(["bug"], Strings(data["labels"]));
        Assert.Equal(["amy"], Strings(data["assignees"]));
        Assert.Equal("v1", data["milestone"]!.GetValue<string>());
        Assert.Equal("bob", data["author"]!.GetValue<string>());
        Assert.Equal("Steps:\n1. Unplug the device.", data["body"]!.GetValue<string>());
        Assert.Equal("open", data["state"]!.GetValue<string>());
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero), Time(data["createdAt"]));
        Assert.True(data.ContainsKey("workshop"), "The issue has no workshop field.");
    }

    [Fact]
    [Trait("AC", "issue.show")]
    public void Show_OfAMissingIssue_FailsAndNamesIt()
    {
        _repo.Tracker.Answer("gh issue view 99", 1,
            "stderr: GraphQL: Could not resolve to an issue or pull request with the number of 99. (repository.issue)");

        var result = _repo.Json("issue", "show", "99");

        AssertFailed(result);
        Assert.Contains("99", result["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "issue.create")]
    public void Create_PassesTitleAndBody_AndReadsTheNewIssueFromTheUrl()
    {
        _repo.Tracker.Answer("gh issue create", 0, "https://github.com/o/r/issues/34");

        var result = _repo.Json("issue", "create", "--title", "T", "--body", "B");

        AssertOk(result);
        var call = Assert.Single(_repo.Tracker.CallsOf("gh", "issue", "create"));
        Assert.Equal(["T"], FakeTracker.Values(call, "--title"));
        Assert.Equal(["B"], FakeTracker.Values(call, "--body"));
        Assert.Equal(34, result["data"]!["number"]!.GetValue<int>());
        Assert.Equal("https://github.com/o/r/issues/34", result["data"]!["url"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "issue.create")]
    public void Create_WithABodyFile_PassesTheFileOn()
    {
        File.WriteAllText(Path.Combine(_repo.Repo.Root, "f.md"), "Body from a file");
        _repo.Tracker.Answer("gh issue create", 0, "https://github.com/o/r/issues/35");

        var result = _repo.Json("issue", "create", "--title", "T", "--body-file", "f.md");

        AssertOk(result);
        var call = Assert.Single(_repo.Tracker.CallsOf("gh", "issue", "create"));
        var file = Assert.Single(FakeTracker.Values(call, "--body-file"));
        Assert.Equal(Path.Combine(_repo.Repo.Root, "f.md"), Path.GetFullPath(file, _repo.Repo.Root));
        Assert.Equal(35, result["data"]!["number"]!.GetValue<int>());
    }

    [Fact]
    [Trait("AC", "issue.create")]
    public void Create_WithoutATitle_IsAUsageErrorAndRunsNoTool()
    {
        var (code, _, _) = _repo.Run(_repo.Repo.Root, "issue", "create", "--body", "B", "--json");

        Assert.Equal(64, code);
        Assert.Empty(_repo.Tracker.Calls);
    }

    [Fact]
    [Trait("AC", "issue.help")]
    public void Help_ListsTheIssueCommandsAndStartIssue()
    {
        var (code, output, error) = _repo.Run(_repo.Repo.Root, "--help");
        Assert.True(code == 0, error);
        Assert.Contains("issue list", output);
        Assert.Contains("issue show", output);
        Assert.Contains("issue create", output);
        Assert.Contains("--issue", output);

        var (issueCode, issueHelp, issueError) = _repo.Run(_repo.Repo.Root, "issue", "--help");
        Assert.True(issueCode == 0, issueError);
        Assert.Contains("issue list", issueHelp);
        Assert.Contains("issue show", issueHelp);
        Assert.Contains("issue create", issueHelp);
        Assert.Empty(_repo.Tracker.Calls);
    }
}
