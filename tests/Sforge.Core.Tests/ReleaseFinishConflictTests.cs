using Sforge.Core.Git;
using Sforge.Core.Release;

namespace Sforge.Core.Tests;

/// <summary>A conflict while release finish merges main back into develop is resolved on develop, not on the release branch.</summary>
public sealed class ReleaseFinishConflictTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    private readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    [Fact]
    public void AConflictOnDevelop_SaysToMergeByHand_AndTheRerunKeepsThatMerge()
    {
        _repo.SetUpSforge();
        _repo.Git.Run("tag", "v1.0.0", "main");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Commit(_repo.Git, "a.txt", "start\n", "feat: a");
        var started = ReleaseService.Start(_repo.Root, "1.1.0", Now);
        Assert.True(started.ExitCode == ExitCodes.Ok, started.Message);
        var release = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-release-v1-1-0");
        _repo.Commit(new GitRunner(release), "a.txt", "release\n", "fix: a in the release");
        _repo.Commit(_repo.Git, "a.txt", "develop\n", "feat: a on develop");

        var stopped = ReleaseService.Finish(release, confirmed: true);

        Assert.Equal(ExitCodes.Error, stopped.ExitCode);
        Assert.Contains("CONFLICT", stopped.Message, StringComparison.Ordinal);
        Assert.Contains("merge main into develop by hand", stopped.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, _repo.Git.Run("status", "--porcelain", "-uno").Output.Trim());

        _repo.Git.TryRun("merge", "--no-ff", "-q", "main");
        _repo.Commit(_repo.Git, "a.txt", "both\n", "Merge branch 'main' into develop");
        var byHand = _repo.Git.Run("rev-parse", "develop").Output;
        var finished = ReleaseService.Finish(release, confirmed: true);

        Assert.True(finished.ExitCode == ExitCodes.Ok, finished.Message);
        Assert.Equal(byHand, _repo.Git.Run("rev-parse", "develop").Output);
        Assert.True(_repo.Git.IsAncestor("v1.1.0", "develop"));
    }
}
