using Sforge.Cli;
using Sforge.Core.Git;
using Sforge.Core.Release;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>"preReleases": false</c> in <c>.sforge.json</c>: the release commands refuse every pre-release version and
/// point to a final release; without the setting, pre-releases work as before.
/// </summary>
public sealed class ReleaseNoPreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now.Date);

    // A packageCommand target: writes dist\Other-v<version>.zip and prints its Package line.
    private const string PackCmd = "@echo off\r\nmkdir dist 2>nul\r\necho cmd %SFORGE_VERSION%> dist\\Other-v%SFORGE_VERSION%.zip\r\necho Package: %CD%\\dist\\Other-v%SFORGE_VERSION%.zip\r\n";

    private readonly TempRepo _repo = new();

    public ReleaseNoPreTests()
    {
        _repo.SetUpSforge();
        _repo.Git.Run("tag", "v1.0.0", "main");

        // develop gets one merged feature after v1.0.0, so the next final version is 1.1.0.
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Commit(_repo.Git, ".gitignore", File.ReadAllText(Path.Combine(_repo.Root, ".gitignore")) + "dist/\n", "chore: ignore dist");
        _repo.Git.Run("checkout", "-q", "-b", "feat/export");
        _repo.Commit(_repo.Git, "export.txt", "x", "feat: export");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", "Merge branch 'feat/export' into develop\n\nfeat(export): CSV export", "feat/export");
        _repo.Git.Run("checkout", "-q", "main");
    }

    public void Dispose() => _repo.Dispose();

    private string ReleaseWorktree => Path.Combine(_repo.Root, ".claude", "worktrees", "20261216-release-v1-1-0");

    /// <summary>Commits <paramref name="extra"/> (JSON members) into the .sforge.json on develop, replacing an earlier preReleases.</summary>
    private void Settings(string extra)
    {
        _repo.Git.Run("checkout", "-q", "develop");
        var path = Path.Combine(_repo.Root, ".sforge.json");

        // A duplicate key would let the last one win, so an earlier "preReleases" member goes first.
        var current = string.Join("\n", File.ReadAllText(path).Split('\n').Where(l => !l.TrimStart().StartsWith("\"preReleases\"", StringComparison.Ordinal)));
        var text = current.Replace("\"version\": 1,", "\"version\": 1,\n  " + extra + ",");
        _repo.Commit(_repo.Git, ".sforge.json", text, "chore: settings");
        _repo.Git.Run("checkout", "-q", "main");
    }

    private string[] Tags() =>
        _repo.Git.Run("tag", "--list").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).Order().ToArray();

    private static (int Code, string Out, string Err) Cli(string cwd, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run(args, new StringReader(string.Empty), stdout, stderr, cwd);
        return (code, stdout.ToString(), stderr.ToString());
    }

    /// <summary>The refusal names the setting and the way to a final release.</summary>
    private static void AssertNamesTheSetting(string message)
    {
        Assert.Contains("preReleases", message, StringComparison.Ordinal);
        Assert.Contains("sforge release start --version X.Y.Z", message, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("AC", "release.no-pre-tag")]
    [InlineData("alpha")]
    [InlineData("beta")]
    public void Tag_OnDevelop_IsRefusedAndMakesNoTag(string kind)
    {
        Settings("\"preReleases\": false");
        var before = Tags();

        var (code, output, error) = Cli(_repo.Root, "release", "tag", kind);

        Assert.Equal(ExitCodes.Error, code);
        AssertNamesTheSetting(output + error);
        Assert.Equal(before, Tags());
    }

    [Fact]
    [Trait("AC", "release.no-pre-tag")]
    public void TagRc_OnAnOpenRelease_IsRefusedAndMakesNoTag()
    {
        Settings("\"preReleases\": false");
        Assert.Equal(ExitCodes.Ok, ReleaseService.Start(_repo.Root, "1.1.0", Now).ExitCode);
        var before = Tags();

        var (code, output, error) = Cli(_repo.Root, "release", "tag", "rc");

        Assert.Equal(ExitCodes.Error, code);
        AssertNamesTheSetting(output + error);
        Assert.Equal(before, Tags());
    }

    [Theory]
    [Trait("AC", "release.no-pre-tag")]
    [InlineData(null)]
    [InlineData("\"preReleases\": true")]
    public void WithoutTheSettingOrWithTrue_PreReleasesWorkAsBefore(string? extra)
    {
        if (extra is not null)
        {
            Settings(extra);
        }

        var tag = ReleaseService.Tag(_repo.Root, "alpha", Today);
        Assert.Equal(ExitCodes.Ok, tag.ExitCode);
        Assert.Contains("v1.1.0-alpha1", Tags());

        var plan = ReleasePlan.Run(_repo.Root, "beta", Today);
        Assert.Equal(ExitCodes.Ok, plan.ExitCode);
        Assert.Equal("1.1.0-beta1", Assert.IsType<ReleaseRecommendation>(plan.Data).Recommended);

        // The guard of this test: with false, the same tag would be refused.
        Settings("\"preReleases\": false");
        Assert.Equal(ExitCodes.Error, ReleaseService.Tag(_repo.Root, "alpha", Today).ExitCode);
    }

    [Fact]
    [Trait("AC", "release.no-pre-plan")]
    public void PlanWithPre_IsRefused_ButThePlainPlanRecommendsAFinalVersion()
    {
        Settings("\"preReleases\": false");

        var (code, output, error) = Cli(_repo.Root, "release", "plan", "--pre", "alpha");
        Assert.Equal(ExitCodes.Error, code);
        AssertNamesTheSetting(output + error);

        var plain = ReleasePlan.Run(_repo.Root, null, Today);
        Assert.Equal(ExitCodes.Ok, plain.ExitCode);
        Assert.Equal("1.1.0", Assert.IsType<ReleaseRecommendation>(plain.Data).Recommended);
    }

    [Fact]
    [Trait("AC", "release.no-pre-start")]
    public void StartWithAPreReleaseVersion_NamesTheSetting_AndAFinalVersionStarts()
    {
        Settings("\"preReleases\": false");

        var (code, output, error) = Cli(_repo.Root, "release", "start", "--version", "1.1.0-alpha1");
        Assert.Equal(ExitCodes.Error, code);
        AssertNamesTheSetting(output + error);
        Assert.False(_repo.Git.BranchExists("release/v1.1.0-alpha1"));

        var final = ReleaseService.Start(_repo.Root, "1.1.0", Now);
        Assert.True(final.ExitCode == ExitCodes.Ok, final.Message);
        Assert.Equal("release/v1.1.0", new GitRunner(ReleaseWorktree).CurrentBranch());
    }

    [Fact]
    [Trait("AC", "release.no-pre-start")]
    public void Finish_OnAPreReleaseBranch_IsRefusedAndMergesNothing()
    {
        // A workshop made by hand on a pre-release branch; release start never makes one.
        const string branch = "release/v1.1.0-alpha1";
        var worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261216-release-v1-1-0-alpha1");
        _repo.Git.Run("worktree", "add", "-q", "-b", branch, worktree, "develop");
        var workshop = new Workshop(worktree);
        Directory.CreateDirectory(workshop.LocalFolder);
        File.WriteAllText(Path.Combine(workshop.LocalFolder, ".gitignore"), "*\n");
        File.WriteAllText(workshop.ReqPath, ReqFile.CreateSkeleton(TaskId.Create(Today, "release-v1-1-0-alpha1"), TaskType.Chore,
            "Release v1.1.0-alpha1", branch, "develop", Now));
        var mainBefore = _repo.Git.Run("rev-parse", "main").Output.Trim();

        var outcome = ReleaseService.Finish(worktree, confirmed: true);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("is not a release/vX.Y.Z or hotfix/vX.Y.Z branch", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(mainBefore, _repo.Git.Run("rev-parse", "main").Output.Trim());
        Assert.DoesNotContain("v1.1.0-alpha1", Tags());

        // The lock of this case also needs the refusal of release start to name the setting.
        Settings("\"preReleases\": false");
        AssertNamesTheSetting(ReleaseService.Start(_repo.Root, "1.1.0-alpha1", Now).Message);
    }

    [Fact]
    [Trait("AC", "release.no-pre-package")]
    public void PackageWithAPreReleaseVersion_IsRefused_AndRunsNoPackageCommand()
    {
        _repo.Git.Run("checkout", "-q", "develop");
        Directory.CreateDirectory(Path.Combine(_repo.Root, "tools"));
        _repo.Commit(_repo.Git, "tools/pack.cmd", PackCmd, "chore: package command");
        _repo.Git.Run("checkout", "-q", "main");
        Settings("\"preReleases\": false,\n  \"packageCommand\": \"tools\\\\pack.cmd\"");
        Assert.Equal(ExitCodes.Ok, ReleaseService.Start(_repo.Root, "1.1.0", Now).ExitCode);

        var (code, output, error) = Cli(ReleaseWorktree, "release", "package", "--version", "1.1.0-rc1");

        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains("preReleases", output + error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(ReleaseWorktree, "dist")));
        Assert.False(File.Exists(Path.Combine(new Workshop(ReleaseWorktree).LocalFolder, ReleaseService.PackageRecordFile)));
    }
}
