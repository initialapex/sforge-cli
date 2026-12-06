using Sforge.Core.Release;
using Sforge.Core.Setup;

namespace Sforge.Core.Tests;

public sealed class ReleasePlanTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 6);
    private readonly TempRepo _repo = new();

    public ReleasePlanTests()
    {
        _repo.SetUpSforge();
        _repo.Git.Run("tag", "v1.2.3");
        _repo.Git.Run("checkout", "-q", "develop");
    }

    public void Dispose() => _repo.Dispose();

    /// <summary>Merges a task branch into develop the way sforge does: --no-ff, with the PR title in the body.</summary>
    private void MergeTask(string branch, string prTitle, string? extra = null)
    {
        _repo.Git.Run("checkout", "-q", "-b", branch, "develop");
        _repo.Commit(_repo.Git, branch.Replace('/', '-') + ".txt", "x", "work");
        _repo.Git.Run("checkout", "-q", "develop");
        var message = $"Merge branch '{branch}' into develop\n\n{prTitle}" + (extra is null ? string.Empty : $"\n\n{extra}");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", message, branch);
    }

    private Outcome Plan(string? pre = null) => ReleasePlan.Run(_repo.Root, pre, Today);

    [Fact]
    [Trait("AC", "release.plan-prerelease-format")]
    public void PreRelease_UsesTheSsBuildForm()
    {
        MergeTask("feat/export", "feat(export): CSV export");
        var outcome = Plan("rc");
        Assert.Contains("Recommended: v1.3.0-rc1 ", outcome.Message);
        Assert.Equal("1.3.0-rc1", ((ReleaseRecommendation)outcome.Data!).Recommended);
    }

    [Fact]
    public void FixesOnly_RecommendAPatch()
    {
        MergeTask("fix/crash", "fix(app): no crash on start");
        Assert.Contains("Recommended: v1.2.4", Plan().Message);
    }

    [Fact]
    public void AFeature_RecommendsAMinor()
    {
        MergeTask("fix/crash", "fix(app): no crash on start");
        MergeTask("feat/export", "feat(export): CSV export");
        var plan = Plan();
        Assert.Contains("Recommended: v1.3.0", plan.Message);
        Assert.Contains("### Features\n\n- CSV export", plan.Message);
        Assert.Contains("### Fixes\n\n- no crash on start", plan.Message);
    }

    [Fact]
    public void ABreakingChange_RecommendsAMajor()
    {
        MergeTask("feat/protocol", "feat(protocol): frame v2", "BREAKING CHANGE: v1 devices need a firmware update");
        var plan = Plan();
        Assert.Contains("Recommended: v2.0.0", plan.Message);
        Assert.Contains("### Breaking changes", plan.Message);
    }

    [Fact]
    public void PreReleases_CountUp()
    {
        MergeTask("feat/export", "feat(export): CSV export");
        Assert.Contains("Recommended: v1.3.0-rc1 ", Plan("rc").Message);

        // ss-build form; an earlier dot-form tag continues the sequence.
        _repo.Git.Run("tag", "v1.3.0-rc1");
        Assert.Contains("Recommended: v1.3.0-rc2 ", Plan("rc").Message);
        _repo.Git.Run("tag", "v1.3.0-rc.5");
        Assert.Contains("Recommended: v1.3.0-rc6 ", Plan("rc").Message);
        Assert.Contains("Recommended: v1.3.0-beta1 ", Plan("beta").Message);
        Assert.Equal(ExitCodes.Error, Plan("gamma").ExitCode);
    }

    [Fact]
    public void WithoutAnyRelease_TheFirstVersionIs010()
    {
        using var fresh = new TempRepo();
        fresh.SetUpSforge();
        Assert.Contains("Recommended: v0.1.0", ReleasePlan.Run(fresh.Root, null, Today).Message);
    }
}
