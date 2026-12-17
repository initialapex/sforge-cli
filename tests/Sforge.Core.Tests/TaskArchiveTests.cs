using System.Text.Json.Nodes;
using Sforge.Core.Archive;
using Sforge.Core.Git;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>The archive a task leaves at close, abandon, and release finish (archive-*).</summary>
public sealed class TaskArchiveTests : IDisposable
{
    private const string Id = "20261206-settings-page";
    private const string Branch = "feat/settings-page";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 9, 0, 0, TimeSpan.FromHours(8));
    private readonly TempRepo _repo = new();

    public TaskArchiveTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "settings-page", "Settings page", null, Now));
    }

    public void Dispose() => _repo.Dispose();

    private string Worktree => Path.Combine(_repo.Root, ".claude", "worktrees", Id);

    private string Archive => Path.Combine(_repo.Root, ".sforge", "archive", Id);

    private static string? Lead(string name) => name == Participants.ClaudeCodeVariable ? "1" : null;

    private static string? UiUx(string name) => name == Participants.RoleVariable ? "ui-ux" : null;

    private static PostInput To(string to, string kind, string body, string? replyTo = null, params string[] refs) =>
        new([to], kind, replyTo, refs, null, body);

    /// <summary>
    /// A design thread: the lead asks, ui-ux proposes with a mockup, asks for a decision, the lead relays the developer's
    /// answer, and closes the thread. Returns the thread id.
    /// </summary>
    private string DesignThread()
    {
        File.WriteAllText(Path.Combine(Worktree, ".sforge", "req.md"),
            File.ReadAllText(Path.Combine(Worktree, ".sforge", "req.md"))
                .Replace("<!-- One or two sentences: the problem to solve or the outcome wanted. -->", "A settings page for the oven."));
        Directory.CreateDirectory(Path.Combine(Worktree, ".sforge", "scratch"));
        File.WriteAllText(Path.Combine(Worktree, ".sforge", "scratch", "settings-v1.html"), "<html>mockup v1</html>");

        Assert.Equal(ExitCodes.Ok, ThreadCommands.Open(Worktree, new ThreadOpenInput("Settings layout", "settings-layout", ["ui-ux"], true), Lead, Now).ExitCode);
        var store = ThreadStore.Find(Worktree).Store!;
        var thread = store.LoadAll().Single().Id;
        ThreadCommands.Post(Worktree, thread, To("ui-ux", MessageKinds.Message, "Please design the settings page."), Lead, Now.AddMinutes(1));
        ThreadCommands.Post(Worktree, thread, To("lead", MessageKinds.Proposal, "Mockup v1: one column.", null, ".sforge/scratch/settings-v1.html"), UiUx, Now.AddMinutes(2));
        ThreadCommands.Post(Worktree, thread, To("lead", MessageKinds.DecisionRequest, "Tabs or one long page?"), UiUx, Now.AddMinutes(3));
        var request = store.Messages(thread).Single(m => m.Kind == MessageKinds.DecisionRequest).Id;
        ThreadCommands.Post(Worktree, thread, new PostInput(["ui-ux"], MessageKinds.Answer, request, [], Participants.Developer, "The developer chose one long page."), Lead, Now.AddMinutes(4));
        ThreadCommands.Close(Worktree, thread, "Mockup v1, one long page", Lead, Now.AddMinutes(5));
        return thread;
    }

    private void Merge()
    {
        _repo.Commit(new GitRunner(Worktree), "settings.txt", "settings", "feat: settings page");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", Branch);
    }

    /// <summary>Sets archiveRoot in the main checkout's .sforge.json; call after <see cref="Merge"/> checks out develop.</summary>
    private void SetArchiveRoot(string value)
    {
        var path = Path.Combine(_repo.Root, ".sforge.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["archiveRoot"] = value;
        File.WriteAllText(path, json.ToJsonString());
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(parts)).Replace("\r\n", "\n");

    [Fact]
    [Trait("AC", "archive.close")]
    public void Close_ArchivesTheReqFileTheIndexAndTheMeetingRecord()
    {
        var thread = DesignThread();
        var req = File.ReadAllText(Path.Combine(Worktree, ".sforge", "req.md"));
        Merge();

        var outcome = TaskService.Close(_repo.Root, Id, (_, _) => null);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Equal(req, File.ReadAllText(Path.Combine(Archive, "req.md")));
        var workspace = Read(Archive, "workspace.md");
        Assert.Contains("task: " + Id + "\n", workspace);
        Assert.Contains("title: Settings page\n", workspace);
        Assert.Contains("type: feat\n", workspace);
        Assert.Contains("branch: " + Branch + "\n", workspace);
        Assert.Contains("status: merged\n", workspace);
        Assert.Contains("A settings page for the oven.", workspace);
        Assert.Contains($"(meetings/{thread}.md)", workspace);
        Assert.Contains("Mockup v1, one long page", workspace);
        Assert.False(Directory.Exists(Worktree));
        Assert.False(_repo.Git.BranchExists(Branch));
    }

    [Fact]
    [Trait("AC", "archive.close")]
    public void TheMeetingRecord_HoldsTheThreadInOrderWithTheDecisionRequestsAndTheMockup()
    {
        var thread = DesignThread();
        Merge();

        TaskService.Close(_repo.Root, Id, (_, _) => null);

        var record = Read(Archive, "meetings", thread + ".md");
        Assert.Contains("topic: Settings layout\n", record);
        Assert.Contains("thread: " + thread + "\n", record);
        Assert.Contains("state: closed\n", record);
        Assert.Contains("participants: [lead, developer, ui-ux]\n", record);
        Assert.Contains("messages: 4\n", record);
        Assert.Contains("outcome: Mockup v1, one long page\n", record);

        var requests = record[record.IndexOf("## Decision requests", StringComparison.Ordinal)..record.IndexOf("## Discussion", StringComparison.Ordinal)];
        Assert.Contains("Tabs or one long page?", requests);
        Assert.Contains("The developer chose one long page.", requests);

        var discussion = record[record.IndexOf("## Discussion", StringComparison.Ordinal)..];
        var order = new[] { "Please design the settings page.", "Mockup v1: one column.", "Tabs or one long page?", "The developer chose one long page." }
            .Select(text => discussion.IndexOf(text, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.Contains("](../scratch/settings-v1.html)", discussion);
        Assert.Equal("<html>mockup v1</html>", File.ReadAllText(Path.Combine(Archive, "scratch", "settings-v1.html")));
    }

    /// <summary>Adds Decisions to the req file: one per (slug, decision, by, source or null).</summary>
    private void AddDecisions(params (string Slug, string Decision, string By, string? Source)[] decisions)
    {
        var path = Path.Combine(Worktree, ".sforge", "req.md");
        var entries = string.Concat(decisions.Select(d =>
            $"### {d.Slug}\n- decision: {d.Decision}\n- why: Asked.\n- by: {d.By}\n" + (d.Source is null ? string.Empty : $"- source: {d.Source}\n") + "\n"));
        var text = File.ReadAllText(path).Replace("\r\n", "\n");
        var start = text.IndexOf("## Decisions\n", StringComparison.Ordinal) + "## Decisions\n".Length;
        File.WriteAllText(path, text[..start] + "\n" + entries + text[start..]);
    }

    private string DecisionRequestOf(string thread) =>
        ThreadStore.Find(Worktree).Store!.Messages(thread).Single(m => m.Kind == MessageKinds.DecisionRequest).Id;

    [Fact]
    [Trait("AC", "req-source.archive")]
    public void Close_NotesWhichDecisionCameFromWhichThread()
    {
        var thread = DesignThread();
        var request = DecisionRequestOf(thread);
        AddDecisions(("page-layout", "One long page.", "developer", $"{thread}#{request}"), ("storage", "Settings in a JSON file.", "agent", null));
        Merge();

        var outcome = TaskService.Close(_repo.Root, Id, (_, _) => null);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        var record = Read(Archive, "meetings", thread + ".md");
        var requests = record[record.IndexOf("## Decision requests", StringComparison.Ordinal)..record.IndexOf("## Decisions\n", StringComparison.Ordinal)];
        Assert.Contains("→ decision `page-layout`: One long page.", requests);
        var decisions = record[record.IndexOf("## Decisions\n", StringComparison.Ordinal)..record.IndexOf("## Discussion", StringComparison.Ordinal)];
        Assert.Contains("- `page-layout`: One long page.", decisions);
        Assert.Contains(request, decisions);
        Assert.DoesNotContain("storage", decisions);

        var workspace = Read(Archive, "workspace.md");
        Assert.Contains("## Decisions\n", workspace);
        Assert.Contains($"| `page-layout`: One long page. | developer | [Settings layout](meetings/{thread}.md) · {request} |", workspace);
        Assert.Contains("| `storage`: Settings in a JSON file. | agent | — |", workspace);
    }

    [Fact]
    [Trait("AC", "req-source.archive")]
    public void ABrokenSource_IsArchivedAsText()
    {
        DesignThread();
        AddDecisions(("page-layout", "One long page.", "developer", "20261206-0000-gone#20261206000000000-abcdef"));

        var outcome = TaskService.Abandon(_repo.Root, Id, confirmed: true, reason: "dropped");

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Contains("| `page-layout`: One long page. | developer | `20261206-0000-gone#20261206000000000-abcdef` |", Read(Archive, "workspace.md"));
    }

    [Fact]
    public void AThreadWithoutRecordedCosts_LeavesTheCostEmpty()
    {
        // Background role sessions do not report their cost: unknown is not zero (rc1 finding).
        var thread = DesignThread();
        Merge();

        TaskService.Close(_repo.Root, Id, (_, _) => null);

        Assert.Contains("\ncost: \n", Read(Archive, "meetings", thread + ".md"));
    }

    [Fact]
    public void TheDecisionRequests_NameTheDeveloperWhoseAnswerTheLeadRelayed()
    {
        var thread = DesignThread();
        Merge();

        TaskService.Close(_repo.Root, Id, (_, _) => null);

        Assert.Contains(" developer (via lead): The developer chose one long page.\n", Read(Archive, "meetings", thread + ".md"));
    }

    [Fact]
    [Trait("AC", "archive.close-without-threads")]
    public void Close_WithoutThreads_ArchivesTheIndexAndTheReqFileOnly()
    {
        Merge();

        var outcome = TaskService.Close(_repo.Root, Id, (_, _) => null);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Contains("status: merged\n", Read(Archive, "workspace.md"));
        Assert.True(File.Exists(Path.Combine(Archive, "req.md")));
        Assert.False(Directory.Exists(Path.Combine(Archive, "meetings")));
        Assert.False(Directory.Exists(Path.Combine(Archive, "scratch")));
    }

    [Fact]
    [Trait("AC", "archive.root-setting")]
    public void ARelativeArchiveRoot_IsTakenFromTheMainCheckout()
    {
        Merge();
        SetArchiveRoot("../records");

        TaskService.Close(_repo.Root, Id, (_, _) => null);

        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(_repo.Root)!, "records", Id, "workspace.md")));
        Assert.False(Directory.Exists(Archive));
    }

    [Fact]
    [Trait("AC", "archive.root-setting")]
    public void AnArchiveRoot_ExpandsEnvironmentVariables()
    {
        var folder = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "mine");
        Environment.SetEnvironmentVariable("SFORGE_TEST_ARCHIVE", folder);
        try
        {
            Merge();
            SetArchiveRoot("%SFORGE_TEST_ARCHIVE%/sforge");

            TaskService.Close(_repo.Root, Id, (_, _) => null);

            Assert.True(File.Exists(Path.Combine(folder, "sforge", Id, "workspace.md")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SFORGE_TEST_ARCHIVE", null);
        }
    }

    [Fact]
    [Trait("AC", "archive.abandon-reason")]
    public void Abandon_WithAReason_ArchivesTheTaskThenDeletesIt()
    {
        var thread = DesignThread();

        var outcome = TaskService.Abandon(_repo.Root, Id, confirmed: true, reason: "replaced by the import task");

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        var workspace = Read(Archive, "workspace.md");
        Assert.Contains("status: abandoned\n", workspace);
        Assert.Contains("reason: replaced by the import task\n", workspace);
        Assert.True(File.Exists(Path.Combine(Archive, "req.md")));
        Assert.True(File.Exists(Path.Combine(Archive, "meetings", thread + ".md")));
        Assert.False(Directory.Exists(Worktree));
        Assert.False(_repo.Git.BranchExists(Branch));
    }

    [Fact]
    [Trait("AC", "archive.abandon-reason")]
    public void Abandon_WithoutAReason_KeepsNothing()
    {
        DesignThread();

        var outcome = TaskService.Abandon(_repo.Root, Id, confirmed: true);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.False(Directory.Exists(Archive));
        Assert.False(Directory.Exists(Worktree));
    }

    [Fact]
    [Trait("AC", "archive.failure-keeps-workshop")]
    public void AnArchiveThatCannotBeWritten_StopsTheCloseAndKeepsTheWorkshop()
    {
        var blocked = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "blocked");
        File.WriteAllText(blocked, "a file, not a folder");
        Merge();
        SetArchiveRoot("../blocked");

        var outcome = TaskService.Close(_repo.Root, Id, (_, _) => null);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("blocked", outcome.Message);
        Assert.True(Directory.Exists(Worktree));
        Assert.True(_repo.Git.BranchExists(Branch));
    }

    [Fact]
    [Trait("AC", "archive.pr-link")]
    public void ThePullRequest_IsLinkedFromTheIndexAndTheMeetingRecords()
    {
        var thread = DesignThread();
        Merge();

        var outcome = TaskService.Close(_repo.Root, Id, (_, branch) => branch == Branch ? "https://github.com/o/r/pull/7" : null);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Contains("pr: https://github.com/o/r/pull/7\n", Read(Archive, "workspace.md"));
        Assert.Contains("pr: https://github.com/o/r/pull/7\n", Read(Archive, "meetings", thread + ".md"));
    }

    [Fact]
    [Trait("AC", "archive.pr-link")]
    public void AFailedPullRequestLookup_LeavesThePrEmpty()
    {
        Merge();

        var outcome = TaskService.Close(_repo.Root, Id, (_, _) => throw new InvalidOperationException("gh is not signed in"));

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Contains("pr: \n", Read(Archive, "workspace.md"));
    }
}
