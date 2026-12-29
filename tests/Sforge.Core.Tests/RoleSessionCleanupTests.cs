using Sforge.Core.Git;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// A role's background session runs in the task worktree, and Windows does not delete a folder that a process uses:
/// close and abandon stop the task's background role sessions first (rc1 finding).
/// </summary>
public sealed class RoleSessionCleanupTests : IDisposable
{
    private const string Id = "20261206-settings-page";
    private const string Branch = "feat/settings-page";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 9, 0, 0, TimeSpan.FromHours(8));
    private readonly TempRepo _repo = new();

    public RoleSessionCleanupTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "settings-page", "Settings page", null, Now));
    }

    public void Dispose() => _repo.Dispose();

    private string Worktree => Path.Combine(_repo.Root, ".claude", "worktrees", Id);

    /// <summary>Records every claude command line; answers like <c>claude stop</c> does.</summary>
    internal sealed class StopRecorder : IProcessRunner
    {
        public List<ProcessSpec> Calls { get; } = [];

        public ProcessResult Run(ProcessSpec spec, TimeSpan timeout)
        {
            Calls.Add(spec);
            return new ProcessResult(0, ["stopped " + spec.Arguments[^1]]);
        }
    }

    internal static void WriteRoleSessions(string worktree)
    {
        RoleSessions.Set(worktree, BackgroundBackend.Key, "ui-ux", new RoleSessions.Entry("6e0661c9-ffb9-4119-b562-0cbd88521e53", 0m));
        RoleSessions.Set(worktree, HeadlessBackend.Key, "verifier", new RoleSessions.Entry("aa11bb22-0000-0000-0000-000000000000", 0.4m));
    }

    private void Merge()
    {
        _repo.Commit(new GitRunner(Worktree), "settings.txt", "settings", "feat: settings page");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", Branch);
    }

    [Fact]
    public void Close_StopsTheBackgroundRoleSessionsFromTheMainCheckout()
    {
        WriteRoleSessions(Worktree);
        Merge();
        var claude = new StopRecorder();

        var outcome = TaskService.Close(_repo.Root, Id, (_, _) => null, claude);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        var call = Assert.Single(claude.Calls);
        Assert.Equal("claude", call.File);
        Assert.Equal(["stop", "6e0661c9"], call.Arguments);
        Assert.True(RepoPathsEqual(_repo.Root, call.WorkingDirectory), call.WorkingDirectory);
        Assert.False(Directory.Exists(Worktree));
        Assert.False(_repo.Git.BranchExists(Branch));
    }

    [Fact]
    public void Abandon_StopsTheBackgroundRoleSessions()
    {
        WriteRoleSessions(Worktree);
        var claude = new StopRecorder();

        var outcome = TaskService.Abandon(_repo.Root, Id, confirmed: true, reason: null, claude: claude);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Equal(["stop", "6e0661c9"], Assert.Single(claude.Calls).Arguments);
        Assert.False(Directory.Exists(Worktree));
    }

    [Fact]
    public void Close_WithoutRoleSessions_RunsNoClaudeCommand()
    {
        Merge();
        var claude = new StopRecorder();

        var outcome = TaskService.Close(_repo.Root, Id, (_, _) => null, claude);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Empty(claude.Calls);
    }

    [Fact]
    public void AWorktreeThatCannotBeRemoved_KeepsTheBranchAndSaysHowToFinish()
    {
        Merge();
        var held = Path.Combine(Worktree, "held.txt");
        File.WriteAllText(held, "in use");
        Outcome outcome;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            outcome = TaskService.Close(_repo.Root, Id, (_, _) => null, new StopRecorder(), discardUncommitted: true);
        }

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Archived " + Id, outcome.Message);
        Assert.Contains("sforge close " + Id, outcome.Message);
        Assert.DoesNotContain("git branch -D", outcome.Message);
        Assert.True(_repo.Git.BranchExists(Branch));
        Assert.True(File.Exists(Path.Combine(_repo.Root, ".sforge", "archive", Id, "workspace.md")));
    }

    private static bool RepoPathsEqual(string a, string b) => Repo.RepoLocation.PathsEqual(a, b);
}
