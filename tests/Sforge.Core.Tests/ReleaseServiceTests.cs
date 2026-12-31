using Sforge.Core.Git;
using Sforge.Core.Guard;
using Sforge.Core.Release;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>The release flow: start, pre-release tags, and the class A finish (W-12).</summary>
public sealed class ReleaseServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private readonly TempRepo _repo = new();
    private readonly GitRunner _origin;

    public ReleaseServiceTests()
    {
        _repo.SetUpSforge();
        _repo.Git.Run("tag", "v1.0.0", "main");

        // develop gets a plugin manifest and one merged feature after v1.0.0.
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Commit(_repo.Git, "plugin.json", "{\n  \"name\": \"demo\",\n  \"version\": \"1.0.0\"\n}\n", "chore: add manifest");

        // The repository settings on develop list the manifest as a version file.
        var settings = File.ReadAllText(Path.Combine(_repo.Root, ".sforge.json"))
            .Replace("\"versionFiles\": []", "\"versionFiles\": [\"plugin.json\"]");
        _repo.Commit(_repo.Git, ".sforge.json", settings, "chore: list the version files");
        _repo.Git.Run("checkout", "-q", "-b", "feat/export");
        _repo.Commit(_repo.Git, "export.txt", "x", "feat: export");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", "Merge branch 'feat/export' into develop\n\nfeat(export): CSV export", "feat/export");
        _repo.Git.Run("checkout", "-q", "main");

        _origin = new GitRunner(_repo.AddOrigin());
    }

    public void Dispose() => _repo.Dispose();

    private string Worktree => Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-release-v1-1-0");

    [Fact]
    public void Start_NeedsAVersionAndRecommendsOne()
    {
        var outcome = ReleaseService.Start(_repo.Root, null, Now);
        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Recommended: v1.1.0", outcome.Message);
    }

    [Fact]
    public void Start_OpensTheReleaseWithVersionAndChangelog()
    {
        var outcome = ReleaseService.Start(_repo.Root, "1.1.0", Now);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("\"version\": \"1.1.0\"", File.ReadAllText(Path.Combine(Worktree, "plugin.json")));
        var changelog = File.ReadAllText(Path.Combine(Worktree, "CHANGELOG.md"));
        Assert.StartsWith("# Changelog\n\n## v1.1.0 (2026-12-06)", changelog);
        Assert.Contains("### Features\n\n- CSV export", changelog);
        var release = new GitRunner(Worktree);
        Assert.Equal("release/v1.1.0", release.CurrentBranch());
        Assert.Equal("chore(release): v1.1.0", release.Run("log", "-1", "--format=%s").Output);
        Assert.Equal(string.Empty, release.Run("status", "--porcelain").Output);
        Assert.Contains(TaskService.FindWorkshops(_repo.Root), w => w.Branch == "release/v1.1.0" && w.Type == "release");

        Assert.Contains("still open", ReleaseService.Start(_repo.Root, "1.2.0", Now).Message);
    }

    [Fact]
    [Trait("AC", "release.prerelease-tag-format")]
    public void PreReleaseTags_CountUpOnTheRightBranch()
    {
        var today = DateOnly.FromDateTime(Now.Date);
        _repo.Git.Run("tag", "v1.1.0-alpha.2", "develop");

        Assert.Contains("v1.1.0-alpha3 on develop", ReleaseService.Tag(_repo.Root, "alpha", today).Message);
        Assert.Contains("v1.1.0-beta1 on develop", ReleaseService.Tag(_repo.Root, "beta", today).Message);
        Assert.Contains("v1.1.0-beta2 on develop", ReleaseService.Tag(_repo.Root, "beta", today).Message);
        Assert.True(_repo.Git.TryRun("rev-parse", "--verify", "--quiet", "refs/tags/v1.1.0-beta2").Success);

        Assert.Contains("open release branch", ReleaseService.Tag(_repo.Root, "rc", today).Message);
        ReleaseService.Start(_repo.Root, "1.1.0", Now);
        Assert.Contains("v1.1.0-rc1 on release/v1.1.0", ReleaseService.Tag(_repo.Root, "rc", today).Message);
    }

    [Fact]
    [Trait("AC", "release.start-warns-version-source")]
    public void Start_WarnsWhenTheVersionHasNoSource()
    {
        // A C# project whose version is neither generated nor listed in versionFiles.
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Commit(_repo.Git, ".sforge.json", File.ReadAllText(Path.Combine(_repo.Root, ".sforge.json"))
            .Replace("\"versionFiles\": [\"plugin.json\"]", "\"versionFiles\": []"), "chore: no version files");
        Directory.CreateDirectory(Path.Combine(_repo.Root, "App"));
        _repo.Commit(_repo.Git, "App/App.csproj", "<Project />", "feat: app");
        _repo.Git.Run("checkout", "-q", "main");

        var outcome = ReleaseService.Start(_repo.Root, "1.1.0", Now);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("has no source", outcome.Message);
    }

    [Fact]
    [Trait("AC", "release.start-warns-version-source")]
    public void Start_WarnsAboutOlderGeneratorScripts()
    {
        var bundled = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "bundled");
        Directory.CreateDirectory(bundled);
        File.WriteAllText(Path.Combine(bundled, "Update-GitVersion.ps1"), VersionCheckTests.Script("sforge-script: Update-GitVersion 1.2.0", "body"));
        _repo.Git.Run("checkout", "-q", "develop");
        Directory.CreateDirectory(Path.Combine(_repo.Root, "tools"));
        _repo.Commit(_repo.Git, "tools/Update-GitVersion.ps1", VersionCheckTests.Script("ss-build-script: Update-GitVersion 1.1.0", "old"), "chore: generator");
        _repo.Git.Run("checkout", "-q", "main");

        var outcome = ReleaseService.Start(_repo.Root, "1.1.0", Now, bundled);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("Update-GitVersion.ps1 is older than the bundled one", outcome.Message);
    }

    [Fact]
    public void Finish_ListsTheClassAActionsFirst()
    {
        ReleaseService.Start(_repo.Root, "1.1.0", Now);

        var plan = ReleaseService.Finish(Worktree, confirmed: false);

        Assert.Equal(ExitCodes.NeedsConfirmation, plan.ExitCode);
        Assert.Contains("merge release/v1.1.0 into main", plan.Message);
        Assert.Contains("tag v1.1.0 on main", plan.Message);
        Assert.Contains("push main, develop, and v1.1.0 to origin", plan.Message);
        Assert.False(_repo.Git.TryRun("rev-parse", "--verify", "--quiet", "refs/tags/v1.1.0").Success);

        // From the main checkout, the only open release is found.
        Assert.Equal(plan.Message, ReleaseService.Finish(_repo.Root, confirmed: false).Message);

        var guard = GuardRules.Classify("sforge release finish --yes", new GuardContext(["develop", "main"], null));
        Assert.Contains(guard, f => f.Rule == "sforge-release-finish");
    }

    [Fact]
    [Trait("AC", "release.finish-tag-in-develop")]
    public void Finish_MergesTagsPushesAndCleansUp()
    {
        ReleaseService.Start(_repo.Root, "1.1.0", Now);

        var outcome = ReleaseService.Finish(_repo.Root, confirmed: true);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        // The tag is on main's merge commit, and develop gets main: a version read from the tags is right on both.
        Assert.True(_repo.Git.IsAncestor("v1.1.0", "main"));
        Assert.True(_repo.Git.IsAncestor("v1.1.0", "develop"));
        Assert.Equal(_repo.Git.Run("rev-parse", "main").Output, _repo.Git.Run("rev-parse", "develop^2").Output);
        Assert.Contains("\"version\": \"1.1.0\"", _repo.Git.Run("show", "main:plugin.json").Output);
        Assert.Contains("\"version\": \"1.1.0\"", _repo.Git.Run("show", "develop:plugin.json").Output);
        Assert.Equal(_repo.Git.Run("rev-parse", "main").Output, _origin.Run("rev-parse", "main").Output);
        Assert.Equal(_repo.Git.Run("rev-parse", "develop").Output, _origin.Run("rev-parse", "develop").Output);
        Assert.True(_origin.TryRun("rev-parse", "--verify", "--quiet", "refs/tags/v1.1.0").Success);
        Assert.False(Directory.Exists(Worktree));
        Assert.False(_repo.Git.BranchExists("release/v1.1.0"));
        Assert.Equal("main", _repo.Git.CurrentBranch());
    }

    [Fact]
    [Trait("AC", "archive.release-finish")]
    public void Finish_ArchivesTheReleaseWorkshopFirst()
    {
        ReleaseService.Start(_repo.Root, "1.1.0", Now);
        var req = File.ReadAllText(Path.Combine(Worktree, ".sforge", "req.md"));

        var outcome = ReleaseService.Finish(_repo.Root, confirmed: true);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        var archive = Path.Combine(_repo.Root, ".sforge", "archive", "20261206-release-v1-1-0");
        Assert.Contains("status: released\n", File.ReadAllText(Path.Combine(archive, "workspace.md")).Replace("\r\n", "\n"));
        Assert.Equal(req, File.ReadAllText(Path.Combine(archive, "req.md")));
        Assert.False(Directory.Exists(Worktree));
    }

    [Fact]
    [Trait("AC", "close-rerun.release-finish")]
    public void Finish_WhenTheFolderIsInUse_AdvisesARerunOfClose_WhichFinishesTheJob()
    {
        const string Id = "20261206-release-v1-1-0";
        ReleaseService.Start(_repo.Root, "1.1.0", Now);
        var held = Path.Combine(Worktree, ".sforge", "held.txt");
        File.WriteAllText(held, "in use");
        Outcome outcome;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            outcome = ReleaseService.Finish(_repo.Root, confirmed: true);
        }

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.True(_repo.Git.IsAncestor("v1.1.0", "main"));
        Assert.Contains("process", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sforge close " + Id, outcome.Message);
        Assert.DoesNotContain("git branch -D", outcome.Message);
        Assert.True(_repo.Git.BranchExists("release/v1.1.0"));

        var rerun = TaskService.Close(_repo.Root, Id);

        Assert.True(rerun.ExitCode == ExitCodes.Ok, rerun.Message);
        Assert.False(Directory.Exists(Worktree));
        Assert.False(_repo.Git.BranchExists("release/v1.1.0"));
        Assert.Contains("status: released\n", File.ReadAllText(Path.Combine(_repo.Root, ".sforge", "archive", Id, "workspace.md")).Replace("\r\n", "\n"));
    }

    [Fact]
    public void Finish_StopsTheBackgroundRoleSessionsOfTheWorkshop()
    {
        ReleaseService.Start(_repo.Root, "1.1.0", Now);
        RoleSessionCleanupTests.WriteRoleSessions(Worktree);
        var claude = new RoleSessionCleanupTests.StopRecorder();

        var outcome = ReleaseService.Finish(_repo.Root, confirmed: true, claude);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.Equal(["stop", "6e0661c9"], Assert.Single(claude.Calls).Arguments);
        Assert.False(Directory.Exists(Worktree));
    }

    [Fact]
    [Trait("AC", "release.finish-atomic-push")]
    public void Finish_PushesAllOrNothing_AndRunsAgain()
    {
        ReleaseService.Start(_repo.Root, "1.1.0", Now);
        var other = _repo.CloneOrigin(_origin.WorkingDirectory);
        other.Run("checkout", "-q", "develop");
        _repo.Commit(other, "other.txt", "x", "feat: other");
        other.Run("push", "-q", "origin", "develop");
        var main = _origin.Run("rev-parse", "main").Output;

        // Through the CLI, which turns every failure into an exit code.
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Sforge.Cli.Program.Run(["release", "finish", "--yes"], new StringReader(string.Empty), stdout, stderr, _repo.Root);

        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains("rejected", stdout.ToString() + stderr);
        Assert.Equal(main, _origin.Run("rev-parse", "main").Output);
        Assert.False(_origin.TryRun("rev-parse", "--verify", "--quiet", "refs/tags/v1.1.0").Success);
        Assert.True(Directory.Exists(Worktree));

        _repo.Git.Run("fetch", "-q", "origin");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-edit", "origin/develop");
        _repo.Git.Run("checkout", "-q", "main");
        var again = ReleaseService.Finish(_repo.Root, confirmed: true);

        Assert.True(again.ExitCode == ExitCodes.Ok, again.Message);
        foreach (var name in new[] { "main", "develop", "v1.1.0" })
        {
            Assert.Equal(_repo.Git.Run("rev-parse", name).Output, _origin.Run("rev-parse", name).Output);
        }
    }

    [Fact]
    [Trait("AC", "release.finish-no-package")]
    public void Finish_WithoutAPackageCommand_SaysSoAndFinishes()
    {
        ReleaseService.Start(_repo.Root, "1.1.0", Now);

        Assert.Contains("no package", ReleaseService.Finish(_repo.Root, confirmed: false).Message, StringComparison.OrdinalIgnoreCase);

        var stdout = new StringWriter();
        var code = Sforge.Cli.Program.Run(["release", "finish", "--yes", "--json"], new StringReader(string.Empty), stdout, new StringWriter(), _repo.Root);

        Assert.True(code == ExitCodes.Ok, stdout.ToString());
        Assert.Empty(System.Text.Json.Nodes.JsonNode.Parse(stdout.ToString())!["data"]!["packages"]!.AsArray());
        Assert.True(_origin.TryRun("rev-parse", "--verify", "--quiet", "refs/tags/v1.1.0").Success);
        Assert.False(Directory.Exists(Worktree));
    }

    [Fact]
    [Trait("AC", "release.finish-hotfix")]
    public void AHotfix_FinishesTheSameWay()
    {
        ReleaseService.Start(_repo.Root, "1.1.0", Now);
        ReleaseService.Finish(_repo.Root, confirmed: true);
        TaskService.Start(new StartOptions(_repo.Root, "hotfix", "crash", null, "1.1.1", Now));
        var hotfix = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-crash");
        var git = new GitRunner(hotfix);
        _repo.Commit(git, "fix.txt", "fixed", "fix: crash on start");

        Assert.Contains("no section for v1.1.1", ReleaseService.Finish(hotfix, confirmed: true).Message);

        _repo.Commit(git, "CHANGELOG.md", File.ReadAllText(Path.Combine(hotfix, "CHANGELOG.md"))
            .Replace("# Changelog\n", "# Changelog\n\n## v1.1.1 (2026-12-07)\n\n### Fixes\n\n- No crash on start\n"), "docs: changelog for v1.1.1");
        var outcome = ReleaseService.Finish(hotfix, confirmed: true);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
        Assert.True(_repo.Git.IsAncestor("v1.1.1", "main"));
        Assert.True(_repo.Git.IsAncestor("v1.1.1", "develop"));
        Assert.Equal("fixed", _repo.Git.Run("show", "develop:fix.txt").Output);

        // Run inside the workshop, finish keeps it whole (Windows cannot delete the current directory); close removes it.
        Assert.Contains("sforge close 20261206-crash", outcome.Message);
        Assert.True(File.Exists(Path.Combine(hotfix, ".sforge", "req.md")));
        Assert.Equal(ExitCodes.Ok, TaskService.Close(_repo.Root, "20261206-crash").ExitCode);
        Assert.False(_repo.Git.BranchExists("hotfix/v1.1.1"));
    }

    [Fact]
    public void InsertSection_PutsTheNewReleaseOnTop()
    {
        var result = ReleaseService.InsertSection("# Changelog\n\n## v1.0.0 (2026-01-01)\n\n- first\n", "## v1.1.0 (2026-12-06)\n\n- second\n");
        Assert.Equal("# Changelog\n\n## v1.1.0 (2026-12-06)\n\n- second\n\n## v1.0.0 (2026-01-01)\n\n- first\n", result);
    }
}
