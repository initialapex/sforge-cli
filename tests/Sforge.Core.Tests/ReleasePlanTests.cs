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

    /// <summary>A lookup that is not available: offline, not signed in, or not on GitHub.</summary>
    private static IReadOnlyDictionary<string, MergedPullRequest>? NoLookup(string root) => null;

    /// <summary>Commits on a new branch from develop, one file per commit; leaves develop checked out.</summary>
    private void Branch(string branch, string from, params string[] commits)
    {
        _repo.Git.Run("checkout", "-q", "-b", branch, from);
        for (var i = 0; i < commits.Length; i++)
        {
            _repo.Commit(_repo.Git, $"{branch.Replace('/', '-')}-{i}.txt", "x", commits[i]);
        }

        _repo.Git.Run("checkout", "-q", "develop");
    }

    /// <summary>Merges into develop with GitHub's merge commit subject; returns the merge commit sha.</summary>
    private string MergePullRequest(int number, string branch, string? body, params string[] commits)
    {
        Branch(branch, "develop", commits);
        var message = $"Merge pull request #{number} from o/{branch}" + (body is null ? string.Empty : $"\n\n{body}");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", message, branch);
        return _repo.Git.Run("rev-parse", "HEAD").Output.Trim();
    }

    /// <summary>Merges into develop the way a plain git merge does: only the subject.</summary>
    private string MergeLocal(string branch, params string[] commits)
    {
        Branch(branch, "develop", commits);
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", $"Merge branch '{branch}' into develop", branch);
        return _repo.Git.Run("rev-parse", "HEAD").Output.Trim();
    }

    /// <summary>#7 has no body and its title comes from the lookup; #6 carries its title in the body.</summary>
    private PullRequestLookup TwoPullRequests()
    {
        var help = MergePullRequest(7, "fix/help", null, "fix: work on help");
        MergePullRequest(6, "feat/pack", "feat(release): package checks", "feat: work on packages");
        return _ => new Dictionary<string, MergedPullRequest> { [help] = new(7, "fix(cli): help never runs a command") };
    }

    [Fact]
    [Trait("AC", "release.changelog-pr-title")]
    public void Plan_TakesThePullRequestTitle_FromTheBodyOrTheLookup_WithItsNumber()
    {
        var lookup = TwoPullRequests();

        var plan = ReleasePlan.Run(_repo.Root, null, Today, lookup).Message;

        Assert.Contains("### Features\n\n- package checks (#6)\n", plan, StringComparison.Ordinal);
        Assert.Contains("### Fixes\n\n- help never runs a command (#7)\n", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Merge pull request", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("work on", plan, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.changelog-pr-title")]
    public void Start_WritesThePullRequestTitlesIntoTheChangelog()
    {
        var lookup = TwoPullRequests();
        _repo.Git.Run("checkout", "-q", "main");

        var outcome = ReleaseService.Start(_repo.Root, "1.3.0", new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero), pullRequests: lookup);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        var changelog = File.ReadAllText(Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-release-v1-3-0", "CHANGELOG.md"));
        Assert.Contains("- package checks (#6)\n", changelog, StringComparison.Ordinal);
        Assert.Contains("- help never runs a command (#7)\n", changelog, StringComparison.Ordinal);
        Assert.DoesNotContain("Merge pull request", changelog, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.changelog-branch-commits")]
    public void WithoutAPullRequestTitle_TheBranchCommitsGiveTheLines()
    {
        MergePullRequest(7, "fix/help", null, "fix(cli): help never runs a command", "docs: mention help in the README", "test: lock the tests");
        MergeLocal("fix/crash", "fix: no crash on start");

        var plan = ReleasePlan.Run(_repo.Root, null, Today, NoLookup).Message;

        Assert.Contains("### Fixes\n\n- help never runs a command (#7)\n- no crash on start\n", plan, StringComparison.Ordinal);
        // "set up sforge" is the direct setup commit that the test repository starts with.
        Assert.Contains("### Other changes\n\n- set up sforge\n- mention help in the README (#7)\n", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("lock the tests", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Merge ", plan, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.changelog-untyped-merges")]
    public void GitFlowNamesCount_AndOtherMergesAreListedAsLeftOut()
    {
        MergeLocal("feature/export", "feat: CSV export");
        MergeLocal("bugfix/crash", "fix: no crash");
        var spike = MergeLocal("spike/idea", "feat: idea");
        MergeLocal("release/v1.2.3", "chore(release): v1.2.3");
        Branch("hot-on-main", "main", "fix: hot on main");
        _repo.Git.Run("checkout", "-q", "main");
        _repo.Git.Run("merge", "-q", "--ff-only", "hot-on-main");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", "Merge branch 'main' into develop", "main");

        var plan = ReleasePlan.Run(_repo.Root, null, Today, NoLookup).Message;

        Assert.Contains("### Features\n\n- CSV export\n", plan, StringComparison.Ordinal);
        Assert.Contains("### Fixes\n\n- no crash\n", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("- idea", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("- v1.2.3", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("hot on main", plan, StringComparison.Ordinal);
        Assert.Contains("left out", plan, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"- {spike[..7]} Merge branch 'spike/idea' into develop", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("release/v1.2.3", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("Merge branch 'main'", plan, StringComparison.Ordinal);
    }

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

    /// <summary>
    /// Releases v1.3.0 the Git Flow way: release/v1.3.0 from develop, merged into main and tagged there, then merged
    /// back into develop, so develop never contains the tagged commit.
    /// </summary>
    private void ReleaseOnMain(string version)
    {
        Branch($"release/v{version}", "develop", $"chore(release): v{version}");
        _repo.Git.Run("checkout", "-q", "main");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", $"Merge branch 'release/v{version}'", $"release/v{version}");
        _repo.Git.Run("tag", "-a", $"v{version}", "-m", $"Release v{version}");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", $"Merge branch 'release/v{version}' into develop", $"release/v{version}");
    }

    [Fact]
    [Trait("AC", "release.last-tag-on-main")]
    public void Plan_CountsFromTheReleaseTaggedOnMain()
    {
        MergeTask("feat/export", "feat(export): CSV export");
        ReleaseOnMain("1.3.0");
        MergeTask("fix/crash", "fix(app): no crash on start");

        var plan = Plan();

        Assert.Contains("Last release: v1.3.0. Recommended: v1.3.1 ", plan.Message);
        Assert.Contains("no crash on start", plan.Message);
        Assert.DoesNotContain("CSV export", plan.Message);
        Assert.Contains("Recommended: v1.3.1-alpha1 ", Plan("alpha").Message);
    }

    [Fact]
    [Trait("AC", "release.last-tag-on-main")]
    public void Start_WritesOnlyTheChangesSinceTheReleaseTaggedOnMain()
    {
        MergeTask("feat/export", "feat(export): CSV export");
        ReleaseOnMain("1.3.0");
        MergeTask("fix/crash", "fix(app): no crash on start");
        _repo.Git.Run("checkout", "-q", "main");

        var outcome = ReleaseService.Start(_repo.Root, "1.3.1", new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero), pullRequests: NoLookup);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        var changelog = File.ReadAllText(Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-release-v1-3-1", "CHANGELOG.md"));
        Assert.Contains("no crash on start", changelog, StringComparison.Ordinal);
        Assert.DoesNotContain("CSV export", changelog, StringComparison.Ordinal);
    }
}
