using Sforge.Core.Git;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// Runs a real <c>git commit</c> inside a task worktree, so the installed hook script calls the
/// sforge executable that the build places next to the tests.
/// </summary>
public class GitHookEndToEndTests
{
    private static string Executable => Path.Combine(AppContext.BaseDirectory, "sforge.exe");

    [Fact]
    public void CommitInATaskWorktree_GetsTheTaskTrailer()
    {
        Assert.True(File.Exists(Executable), $"The test needs {Executable}.");
        using var repo = new TempRepo();

        // Setup runs on main and its files stay uncommitted: develop has no .githooks folder.
        SetupService.Run(new SetupOptions(repo.Root, Executable, false));
        TaskService.Start(new StartOptions(repo.Root, "feat", "hook-check", null, null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        var worktree = new GitRunner(Path.Combine(repo.Root, ".claude", "worktrees", "20261206-hook-check"));

        repo.Commit(worktree, "work.txt", "work", "feat: hook check");

        var message = worktree.Run("log", "-1", "--format=%B").Output;
        Assert.Contains("Sforge-Task: 20261206-hook-check", message);
    }
}
