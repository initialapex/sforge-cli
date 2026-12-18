using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>A task linked to an issue: start --issue, the PR body's Closes line, and close closing the issue.</summary>
public sealed class IssueTaskTests : IDisposable
{
    private const string Issue12Url = "https://github.com/o/r/issues/12";
    private const string PullRequestUrl = "https://github.com/o/r/pull/7";

    private const string GhView12 =
        """
        {"assignees":[],"author":{"login":"bob","name":"Bob"},"body":"Steps","createdAt":"2026-12-15T08:00:00Z","labels":[],"milestone":null,"number":12,"state":"OPEN","title":"Crash on reconnect","updatedAt":"2026-12-17T03:43:09Z","url":"https://github.com/o/r/issues/12"}
        """;

    // start fetches from origin, so origin is a local bare repository: nothing here talks to github.com.
    private readonly IssueRepo _repo = new(remoteUrl: null);

    public void Dispose() => _repo.Dispose();

    private string WorktreeOf(string name) =>
        Path.Combine(_repo.Repo.Root, ".claude", "worktrees", $"{DateTimeOffset.Now:yyyyMMdd}-{name}");

    [Fact]
    [Trait("AC", "start.issue")]
    public void StartIssue_TakesTheIssueTitle_AndRecordsTheIssueUrl()
    {
        _repo.Tracker.Answer("gh issue view 12", 0, GhView12);

        var result = _repo.Json("start", "--type", "fix", "--name", "reconnect", "--issue", "12");

        Assert.True(result["exitCode"]!.GetValue<int>() == 0, result["message"]?.GetValue<string>());
        var req = ReqFile.Load(new Workshop(WorktreeOf("reconnect")).ReqPath);
        Assert.Equal("Crash on reconnect", req.Title);
        Assert.Equal(Issue12Url, req.Get("issue"));
        Assert.Equal(Issue12Url, result["data"]!["issue"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "start.issue")]
    public void StartIssue_WithATitle_KeepsTheTitle_AndStillLinksTheIssue()
    {
        _repo.Tracker.Answer("gh issue view 12", 0, GhView12);

        var result = _repo.Json("start", "--type", "fix", "--name", "reconnect", "--issue", "12", "--title", "X");

        Assert.True(result["exitCode"]!.GetValue<int>() == 0, result["message"]?.GetValue<string>());
        var req = ReqFile.Load(new Workshop(WorktreeOf("reconnect")).ReqPath);
        Assert.Equal("X", req.Title);
        Assert.Equal(Issue12Url, req.Get("issue"));
    }

    [Fact]
    [Trait("AC", "start.issue")]
    public void StartIssue_OfAMissingIssue_FailsBeforeAnyBranchOrWorktree()
    {
        _repo.Tracker.Answer("gh issue view 99", 1,
            "stderr: GraphQL: Could not resolve to an issue or pull request with the number of 99. (repository.issue)");

        var result = _repo.Json("start", "--type", "fix", "--name", "reconnect", "--issue", "99");

        Assert.Equal(1, result["exitCode"]!.GetValue<int>());
        Assert.False(_repo.Repo.Git.BranchExists("fix/reconnect"), "A branch was created for a missing issue.");
        Assert.False(Directory.Exists(WorktreeOf("reconnect")), "A worktree was created for a missing issue.");
    }

    [Fact]
    [Trait("AC", "start.issue")]
    public void Start_WithoutIssue_RunsNoTracker_AndLinksNothing()
    {
        var result = _repo.Json("start", "--type", "fix", "--name", "other");

        Assert.True(result["exitCode"]!.GetValue<int>() == 0, result["message"]?.GetValue<string>());
        Assert.DoesNotContain(_repo.Tracker.Calls, c => c[0] is "gh" or "glab");
        Assert.Null(ReqFile.Load(new Workshop(WorktreeOf("other")).ReqPath).Get("issue"));
        Assert.Null(result["data"]!["issue"]);
    }

    private string StartedTask(string name)
    {
        var started = TaskService.Start(new StartOptions(_repo.Repo.Root, "fix", name, "Status panel", null, DateTimeOffset.Now));
        Assert.True(started.ExitCode == 0, started.Message);
        return WorktreeOf(name);
    }

    private static string PrBody(string worktree)
    {
        var outcome = PrCommands.Body(worktree);
        Assert.True(outcome.ExitCode == 0, outcome.Message);
        return File.ReadAllText(Path.Combine(worktree, ".sforge", "pr-body.md")).Replace("\r\n", "\n");
    }

    [Fact]
    [Trait("AC", "pr-body.closes-issue")]
    public void PrBody_OfALinkedTask_HasTheClosesLine()
    {
        var worktree = StartedTask("panel");
        IssueRepo.LinkIssue(worktree, Issue12Url);

        var body = PrBody(worktree);

        Assert.Contains("\nCloses #12\n", "\n" + body + "\n");
    }

    [Fact]
    [Trait("AC", "pr-body.closes-issue")]
    public void PrBody_OfAnUnlinkedTask_HasNoClosesLine()
    {
        var worktree = StartedTask("panel");

        var body = PrBody(worktree);

        Assert.DoesNotContain("Closes #", body);
    }

    /// <summary>A fix task whose branch is merged into develop, linked to issue 12 when <paramref name="linked"/>.</summary>
    private string MergedTask(bool linked)
    {
        var worktree = StartedTask("device");
        if (linked)
        {
            IssueRepo.LinkIssue(worktree, Issue12Url);
        }

        _repo.Repo.Commit(new GitRunner(worktree), "work.txt", "work", "fix work");
        File.Delete(Path.Combine(_repo.Repo.Root, ".sforge.json"));
        _repo.Repo.Git.Run("checkout", "-q", "develop");
        _repo.Repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", "fix/device");
        _repo.SetPlatform("github");
        return worktree;
    }

    private Outcome Close(string worktree) =>
        TaskService.Close(_repo.Repo.Root, Path.GetFileName(worktree), (_, _) => PullRequestUrl, null, _repo.Tracker);

    [Fact]
    [Trait("AC", "close.closes-issue")]
    public void Close_OfALinkedTask_ClosesTheOpenIssue_WithThePullRequestLink()
    {
        var worktree = MergedTask(linked: true);
        _repo.Tracker.Answer("gh issue view 12", 0, """{"state":"OPEN"}""");
        _repo.Tracker.Answer("gh issue close 12", 0, "✓ Closed issue o/r#12 (Crash on reconnect)");

        var outcome = Close(worktree);

        Assert.True(outcome.ExitCode == 0, outcome.Message);
        var call = Assert.Single(_repo.Tracker.CallsOf("gh", "issue", "close", "12"));
        Assert.Contains(PullRequestUrl, Assert.Single(FakeTracker.Values(call, "--comment")));
        Assert.Contains("#12", outcome.Message);
        Assert.False(Directory.Exists(worktree), "The task was not closed.");
    }

    [Fact]
    [Trait("AC", "close.closes-issue")]
    public void Close_OfALinkedTask_LeavesAnAlreadyClosedIssueAlone()
    {
        var worktree = MergedTask(linked: true);
        _repo.Tracker.Answer("gh issue view 12", 0, """{"state":"CLOSED"}""");
        _repo.Tracker.Answer("gh issue close 12", 0, "! Issue o/r#12 (Crash on reconnect) is already closed");

        var outcome = Close(worktree);

        Assert.True(outcome.ExitCode == 0, outcome.Message);
        Assert.Empty(_repo.Tracker.CallsOf("gh", "issue", "close"));
        Assert.False(Directory.Exists(worktree), "The task was not closed.");
    }

    [Fact]
    [Trait("AC", "close.closes-issue")]
    public void Close_WhenClosingTheIssueFails_StillClosesTheTask_AndSaysWhy()
    {
        var worktree = MergedTask(linked: true);
        _repo.Tracker.Answer("gh issue view 12", 0, """{"state":"OPEN"}""");
        _repo.Tracker.Answer("gh issue close 12", 1, "stderr: HTTP 403: Must have admin rights to Repository.");

        var outcome = Close(worktree);

        Assert.True(outcome.ExitCode == 0, outcome.Message);
        Assert.Contains("#12", outcome.Message);
        Assert.Contains("HTTP 403", outcome.Message);
        Assert.False(Directory.Exists(worktree), "The task was not closed.");
    }

    [Fact]
    [Trait("AC", "close.closes-issue")]
    public void Close_OfAnUnlinkedTask_RunsNoIssueCommand()
    {
        var worktree = MergedTask(linked: false);

        var outcome = Close(worktree);

        Assert.True(outcome.ExitCode == 0, outcome.Message);
        Assert.DoesNotContain(_repo.Tracker.Calls, c => c.Contains("issue"));
        Assert.False(Directory.Exists(worktree), "The task was not closed.");
    }
}
