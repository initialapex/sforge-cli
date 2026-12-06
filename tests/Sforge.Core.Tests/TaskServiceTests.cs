using Sforge.Core.Git;
using Sforge.Core.Hooks;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class TaskServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 9, 0, 0, TimeSpan.FromHours(8));

    private static TempRepo SetUpRepo(bool withOrigin = false)
    {
        var repo = new TempRepo();
        if (withOrigin)
        {
            repo.AddOrigin();
        }

        SetupService.Run(new SetupOptions(repo.Root, null, false));
        return repo;
    }

    private static Outcome Start(TempRepo repo, string type = "feat", string name = "device-refresh", string? version = null) =>
        TaskService.Start(new StartOptions(repo.Root, type, name, "Device list refresh", version, Now));

    private static string WorktreeOf(TempRepo repo, string id = "20261206-device-refresh") =>
        Path.Combine(repo.Root, ".claude", "worktrees", id);

    [Fact]
    public void Start_CreatesBranchWorktreeReqAndState()
    {
        using var repo = SetUpRepo();

        var outcome = Start(repo);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.True(repo.Git.BranchExists("feat/device-refresh"));
        var workshop = new Workshop(WorktreeOf(repo));
        Assert.True(workshop.IsWorkshop);
        var req = ReqFile.Load(workshop.ReqPath);
        Assert.Equal("20261206-device-refresh", req.Id);
        Assert.Equal("Device list refresh", req.Title);
        Assert.Equal("develop", req.Base);
        Assert.Equal("idle", StateFile.TryLoad(workshop.StatePath)!.State);
    }

    [Fact]
    public void Start_KeepsTheWorkshopFilesOutOfGit()
    {
        using var repo = SetUpRepo();
        Start(repo);

        var status = new GitRunner(WorktreeOf(repo)).Run("status", "--porcelain", "--ignored=no").Output;

        Assert.Equal(string.Empty, status);
    }

    [Fact]
    public void Start_DoesNotTrackTheBaseBranch()
    {
        using var repo = SetUpRepo(withOrigin: true);
        Start(repo);

        var upstream = repo.Git.TryRun("rev-parse", "--abbrev-ref", "feat/device-refresh@{upstream}");

        Assert.False(upstream.Success);
    }

    [Fact]
    public void Start_RejectsAnExistingBranch()
    {
        using var repo = SetUpRepo();
        repo.Git.Run("branch", "feat/device-refresh");

        var outcome = Start(repo);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("already exists", outcome.Message);
    }

    [Fact]
    public void Start_RejectsABadTypeOrName()
    {
        using var repo = SetUpRepo();
        Assert.Equal(ExitCodes.Error, Start(repo, type: "test").ExitCode);
        Assert.Equal(ExitCodes.Error, Start(repo, name: "Device Refresh").ExitCode);
    }

    [Fact]
    public void Start_NeedsSetupFirst()
    {
        using var repo = new TempRepo();
        var outcome = Start(repo);
        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("/sforge:setup", outcome.Message);
    }

    [Fact]
    public void Start_UsesTheNewerOfLocalAndRemoteBase()
    {
        using var repo = SetUpRepo();
        var bare = repo.AddOrigin();
        var clone = repo.CloneOrigin(bare);
        clone.Run("checkout", "-q", "develop");
        repo.Commit(clone, "remote.txt", "remote", "remote change");
        clone.Run("push", "-q", "origin", "develop");

        var outcome = Start(repo);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.True(File.Exists(Path.Combine(WorktreeOf(repo), "remote.txt")));
    }

    [Fact]
    public void Start_StopsWhenLocalAndRemoteBaseDiverged()
    {
        using var repo = SetUpRepo();
        var bare = repo.AddOrigin();
        var clone = repo.CloneOrigin(bare);
        clone.Run("checkout", "-q", "develop");
        repo.Commit(clone, "remote.txt", "remote", "remote change");
        clone.Run("push", "-q", "origin", "develop");
        repo.Git.Run("checkout", "-q", "develop");
        repo.Commit(repo.Git, "local.txt", "local", "local change");
        repo.Git.Run("checkout", "-q", "main");

        var outcome = Start(repo);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("diverged", outcome.Message);
    }

    [Fact]
    public void Start_Hotfix_BranchesFromTheLatestReleaseTag()
    {
        using var repo = SetUpRepo();
        repo.Git.Run("tag", "v1.0.0");
        repo.Commit(repo.Git, "a.txt", "a", "next");
        repo.Git.Run("tag", "v1.1.0-rc.1");
        repo.Git.Run("tag", "v1.1.0");
        repo.Commit(repo.Git, "b.txt", "b", "after release");
        repo.Git.Run("tag", "v1.2.0-beta.1");

        var outcome = Start(repo, type: "hotfix", name: "crash-on-start", version: "1.1.1");

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.True(repo.Git.BranchExists("hotfix/v1.1.1"));
        var req = ReqFile.Load(new Workshop(WorktreeOf(repo, "20261206-crash-on-start")).ReqPath);
        Assert.Equal("v1.1.0", req.Base);
    }

    [Fact]
    public void Start_Hotfix_NeedsAVersion()
    {
        using var repo = SetUpRepo();
        Assert.Equal(ExitCodes.Error, Start(repo, type: "hotfix", name: "x").ExitCode);
    }

    [Fact]
    public void List_ShowsTheWorkshops()
    {
        using var repo = SetUpRepo();
        Start(repo);
        Start(repo, type: "fix", name: "crash");

        var workshops = TaskService.FindWorkshops(repo.Root);

        Assert.Equal(["20261206-crash", "20261206-device-refresh"], workshops.Select(w => w.Id));
        Assert.Equal("fix/crash", workshops[0].Branch);
        Assert.Equal("spec", workshops[0].Phase);
    }

    [Fact]
    public void List_IgnoresWorktreesWithoutAReqFile()
    {
        using var repo = SetUpRepo();
        repo.Git.Run("worktree", "add", "-q", "-b", "other", Path.Combine(repo.Root, ".claude", "worktrees", "plain"), "develop");

        Assert.Empty(TaskService.FindWorkshops(repo.Root));
    }

    [Fact]
    public void Abandon_AsksFirstAndListsTheLostCommits()
    {
        using var repo = SetUpRepo();
        Start(repo);
        repo.Commit(new GitRunner(WorktreeOf(repo)), "work.txt", "work", "work in progress");

        var ask = TaskService.Abandon(repo.Root, "20261206-device-refresh", confirmed: false);

        Assert.Equal(ExitCodes.NeedsConfirmation, ask.ExitCode);
        Assert.Contains("work in progress", ask.Message);
        Assert.True(Directory.Exists(WorktreeOf(repo)));

        var done = TaskService.Abandon(repo.Root, "20261206-device-refresh", confirmed: true);

        Assert.Equal(ExitCodes.Ok, done.ExitCode);
        Assert.False(Directory.Exists(WorktreeOf(repo)));
        Assert.False(repo.Git.BranchExists("feat/device-refresh"));
    }

    [Fact]
    public void Close_RefusesAnUnmergedTask()
    {
        using var repo = SetUpRepo();
        Start(repo);
        repo.Commit(new GitRunner(WorktreeOf(repo)), "work.txt", "work", "feature work");

        var outcome = TaskService.Close(repo.Root, "20261206-device-refresh");

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.True(Directory.Exists(WorktreeOf(repo)));
    }

    [Fact]
    public void Close_RemovesAMergedTask()
    {
        using var repo = SetUpRepo();
        Start(repo);
        repo.Commit(new GitRunner(WorktreeOf(repo)), "work.txt", "work", "feature work");
        repo.Git.Run("checkout", "-q", "develop");
        repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", "feat/device-refresh");

        var outcome = TaskService.Close(repo.Root, "feat/device-refresh");

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.False(Directory.Exists(WorktreeOf(repo)));
        Assert.False(repo.Git.BranchExists("feat/device-refresh"));
    }

    [Fact]
    public void CommitMsg_AddsTheTaskTrailerInAWorkshop()
    {
        using var repo = SetUpRepo();
        Start(repo);
        var worktree = WorktreeOf(repo);
        var file = Path.Combine(worktree, "MSG");
        File.WriteAllText(file, "feat(list): refresh after reconnect\n");

        GitHooks.CommitMsg(worktree, file);
        GitHooks.CommitMsg(worktree, file);

        var message = File.ReadAllText(file);
        Assert.Contains("Sforge-Task: 20261206-device-refresh", message);
        Assert.Equal(1, message.Split("Sforge-Task:").Length - 1);
    }

    [Fact]
    public void CommitMsg_LeavesCommitsOutsideWorkshopsAlone()
    {
        using var repo = SetUpRepo();
        var file = Path.Combine(repo.Root, "MSG");
        File.WriteAllText(file, "chore: tidy\n");

        GitHooks.CommitMsg(repo.Root, file);

        Assert.Equal("chore: tidy\n", File.ReadAllText(file));
    }

    [Fact]
    public void StateHook_WritesOnlyInsideAWorkshop()
    {
        using var repo = SetUpRepo();
        Start(repo);
        var worktree = WorktreeOf(repo);

        ClaudeHooks.SetState(Path.Combine(worktree), AgentState.Running, Now);
        ClaudeHooks.SetState(repo.Root, AgentState.Running, Now);

        Assert.Equal("running", StateFile.TryLoad(new Workshop(worktree).StatePath)!.State);
        Assert.False(File.Exists(Path.Combine(repo.Root, ".sforge", "state.json")));
    }
}
