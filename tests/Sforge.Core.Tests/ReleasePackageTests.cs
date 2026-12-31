using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Git;
using Sforge.Core.Release;
using Sforge.Core.Versioning;

namespace Sforge.Core.Tests;

/// <summary>release package: the zips of the release commit with their SHA256, a trial until the version is tagged.</summary>
public sealed class ReleasePackageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    // Stands in for New-ReleasePackage.ps1: writes dist/App-v<version>.zip and prints its Package line.
    private const string FakeScript = """
        param([string] $Version = '')
        $dist = Join-Path (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) 'dist'
        New-Item -ItemType Directory -Force $dist | Out-Null
        $zip = Join-Path $dist "App-v$Version.zip"
        [IO.File]::WriteAllText($zip, "zip $Version")
        "Package: $zip"

        """;

    // The project's package script: the script with its package.psd1 beside it.
    private static readonly (string File, string Content)[] PackageScript =
        [("tools/New-ReleasePackage.ps1", FakeScript), ("tools/package.psd1", "@{ Name = 'App' }\n")];

    // A packageCommand target: writes dist\Other-v<version>.zip and prints its Package line.
    private const string PackCmd = "@echo off\r\nmkdir dist 2>nul\r\necho cmd %SFORGE_VERSION%> dist\\Other-v%SFORGE_VERSION%.zip\r\necho Package: %CD%\\dist\\Other-v%SFORGE_VERSION%.zip\r\n";

    private readonly TempRepo _repo = new();

    public ReleasePackageTests()
    {
        _repo.SetUpSforge();
        _repo.Git.Run("tag", "v1.0.0", "main");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Commit(_repo.Git, ".gitignore", File.ReadAllText(Path.Combine(_repo.Root, ".gitignore")) + "dist/\n", "chore: ignore dist");
        _repo.Git.Run("checkout", "-q", "-b", "feat/export");
        _repo.Commit(_repo.Git, "export.txt", "x", "feat: export");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("merge", "-q", "--no-ff", "-m", "Merge branch 'feat/export' into develop\n\nfeat(export): CSV export", "feat/export");
    }

    public void Dispose() => _repo.Dispose();

    private string Worktree => Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-release-v1-1-0");

    /// <summary>Commits files on develop, then opens release/v1.1.0 from it.</summary>
    private void StartRelease(params (string File, string Content)[] files)
    {
        foreach (var (file, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo.Root, file))!);
            _repo.Commit(_repo.Git, file, content, "chore: " + file);
        }

        _repo.Git.Run("checkout", "-q", "main");
        Assert.Equal(ExitCodes.Ok, ReleaseService.Start(_repo.Root, "1.1.0", Now).ExitCode);
    }

    private string Settings(string extra) =>
        File.ReadAllText(Path.Combine(_repo.Root, ".sforge.json")).Replace("\"version\": 1,", "\"version\": 1,\n  " + extra + ",");

    private static string Sha256(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    private static (int Code, JsonNode? Data, string Message) PackageJson(string directory, params string[] extra)
    {
        var stdout = new StringWriter();
        var code = Program.Run(["release", "package", .. extra, "--json"], new StringReader(string.Empty), stdout, new StringWriter(), directory);
        var json = JsonNode.Parse(stdout.ToString())!;
        return (code, json["data"], json["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "release.package-command")]
    public void TheTrackedScript_RunsWithTheReleaseVersion_AndEachZipGetsItsSha256()
    {
        StartRelease(PackageScript);

        var (code, data, message) = PackageJson(Worktree);

        Assert.True(code == 0, message);
        var zip = Path.Combine(Worktree, "dist", "App-v1.1.0.zip");
        Assert.Equal("zip 1.1.0", File.ReadAllText(zip));
        var package = Assert.Single(data!["packages"]!.AsArray())!;
        Assert.Equal(Path.GetFullPath(zip), Path.GetFullPath(package["path"]!.GetValue<string>()), ignoreCase: true);
        Assert.Equal(Sha256(zip), package["sha256"]!.GetValue<string>());
        Assert.Contains($"App-v1.1.0.zip {Sha256(zip)}", message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.package-command")]
    public void PackageCommand_RunsInsteadOfTheScript_WithTheVersionInTheEnvironment()
    {
        const string Pack = "@echo off\r\nmkdir dist 2>nul\r\necho cmd %SFORGE_VERSION%> dist\\Other-v%SFORGE_VERSION%.zip\r\necho Package: %CD%\\dist\\Other-v%SFORGE_VERSION%.zip\r\n";
        _repo.Commit(_repo.Git, ".sforge.json", Settings("\"packageCommand\": \"tools\\\\pack.cmd\""), "chore: package command");
        StartRelease([("tools/pack.cmd", Pack), .. PackageScript]);

        var (code, data, message) = PackageJson(Worktree);

        Assert.True(code == 0, message);
        var package = Assert.Single(data!["packages"]!.AsArray())!;
        Assert.EndsWith("Other-v1.1.0.zip", package["path"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Worktree, "dist", "App-v1.1.0.zip")));
    }

    [Fact]
    [Trait("AC", "release.package-command")]
    public void UncommittedChanges_StopItBeforeAnythingRuns()
    {
        StartRelease(PackageScript);
        File.AppendAllText(Path.Combine(Worktree, "export.txt"), "changed\n");

        var (code, _, message) = PackageJson(Worktree);

        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains("uncommitted", message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(Worktree, "dist")));
    }

    [Theory]
    [Trait("AC", "release.package-command")]
    [InlineData("@echo off\r\nmkdir dist 2>nul\r\necho x> dist\\App.zip\r\necho Package: %CD%\\dist\\App.zip\r\n", "-v1.1.0")]
    [InlineData("@echo off\r\necho nothing to do\r\n", "Package:")]
    [InlineData("@echo off\r\necho broken 1>&2\r\nexit /b 4\r\n", "exit code 4")]
    public void AWrongResult_IsRefusedWithTheReason(string pack, string reason)
    {
        _repo.Commit(_repo.Git, ".sforge.json", Settings("\"packageCommand\": \"tools\\\\pack.cmd\""), "chore: package command");
        StartRelease(("tools/pack.cmd", pack));

        var (code, _, message) = PackageJson(Worktree);

        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains(reason, message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.package-command")]
    public void NoScriptAndNoCommand_MeansNoPackage()
    {
        StartRelease();

        var (code, data, message) = PackageJson(Worktree);

        Assert.Equal(0, code);
        Assert.Contains("no package", message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(data!["packages"]!.AsArray());
    }

    [Fact]
    [Trait("AC", "release.package-command")]
    public void OutsideARelease_TheTagOnHeadOrTheOptionGivesTheVersion()
    {
        Directory.CreateDirectory(Path.Combine(_repo.Root, "tools"));
        _repo.Commit(_repo.Git, "tools/package.psd1", PackageScript[1].Content, "chore: package configuration");
        _repo.Commit(_repo.Git, "tools/New-ReleasePackage.ps1", FakeScript, "chore: package script");

        var (untagged, _, refusal) = PackageJson(_repo.Root);
        Assert.Equal(ExitCodes.Error, untagged);
        Assert.Contains("--version", refusal, StringComparison.Ordinal);

        _repo.Git.Run("tag", "v1.1.0-alpha2");
        _repo.Git.Run("tag", "v1.1.0-alpha1");
        var (tagged, data, message) = PackageJson(_repo.Root);
        Assert.True(tagged == 0, message);
        Assert.EndsWith("App-v1.1.0-alpha2.zip", Assert.Single(data!["packages"]!.AsArray())!["path"]!.GetValue<string>(), StringComparison.Ordinal);

        var (given, givenData, givenMessage) = PackageJson(_repo.Root, "--version", "1.1.0-beta1");
        Assert.True(given == 0, givenMessage);
        Assert.EndsWith("App-v1.1.0-beta1.zip", Assert.Single(givenData!["packages"]!.AsArray())!["path"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.finish-plan")]
    public void Finish_ListsTheStepsInOrder_WithoutAHash()
    {
        StartRelease(PackageScript);
        _repo.AddOrigin();

        var plan = ReleaseService.Finish(Worktree, confirmed: false);

        Assert.Equal(ExitCodes.NeedsConfirmation, plan.ExitCode);
        string[] steps =
        [
            "merge release/v1.1.0 into main (--no-ff)",
            "tag v1.1.0 on main",
            "package v1.1.0",
            "merge main into develop (--no-ff)",
            "push main, develop, and v1.1.0 to origin",
            "remove the workshop",
        ];
        var positions = steps.Select(s => plan.Message.IndexOf(s, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
        Assert.Contains("no trial package", plan.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch("[0-9a-f]{64}", plan.Message);
    }

    [Fact]
    [Trait("AC", "release.finish-plan")]
    public void Finish_NamesAnOlderTrial_AndDoesNotRefuseIt()
    {
        StartRelease(PackageScript);
        Assert.Equal(0, PackageJson(Worktree).Code);
        var release = new GitRunner(Worktree);
        var trial = release.Run("rev-parse", "HEAD").Output[..7];
        _repo.Commit(release, "fix.txt", "fix\n", "fix: block the release");

        var plan = ReleaseService.Finish(Worktree, confirmed: false);

        Assert.Equal(ExitCodes.NeedsConfirmation, plan.ExitCode);
        Assert.Contains("older commit", plan.Message, StringComparison.Ordinal);
        Assert.Contains(trial, plan.Message, StringComparison.Ordinal);
        Assert.DoesNotMatch("[0-9a-f]{64}", plan.Message);
    }

    [Fact]
    [Trait("AC", "release.package-trial")]
    public void OnTheReleaseBranch_ThePackageIsATrial_AndOnTheTagItIsNot()
    {
        StartRelease(PackageScript);

        var (code, _, message) = PackageJson(Worktree);

        Assert.True(code == 0, message);
        Assert.Contains("trial", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("release finish", message, StringComparison.Ordinal);

        new GitRunner(Worktree).Run("tag", "v1.1.0");
        var (tagged, _, taggedMessage) = PackageJson(Worktree);

        Assert.True(tagged == 0, taggedMessage);
        Assert.DoesNotContain("trial", taggedMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("AC", "release.package-worktree-config")]
    public void ThePackageCommandOfTheReleaseBranch_RunsInItsWorktree()
    {
        // develop has no packageCommand; only the release branch commits one.
        var settings = Settings("\"packageCommand\": \"tools\\\\pack.cmd\"");
        StartRelease();
        var release = new GitRunner(Worktree);
        Directory.CreateDirectory(Path.Combine(Worktree, "tools"));
        File.WriteAllText(Path.Combine(Worktree, "tools", "pack.cmd"), PackCmd);
        release.Run("add", "tools/pack.cmd");
        _repo.Commit(release, ".sforge.json", settings, "chore: package command");

        var (code, data, message) = PackageJson(Worktree);

        Assert.True(code == 0, message);
        var package = Assert.Single(data!["packages"]!.AsArray())!;
        Assert.EndsWith("Other-v1.1.0.zip", package["path"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.package-worktree-config")]
    public void ATaskWorktree_ReadsItsOwnSettings()
    {
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(_repo.Root, ".sforge.json")))!.AsObject();
        config["versionFiles"] = new JsonArray("app.json");
        var settings = config.ToJsonString();
        var worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261208-version-files");
        _repo.Git.Run("worktree", "add", "-q", "-b", "chore/version-files", worktree, "develop");
        _repo.Commit(new GitRunner(worktree), ".sforge.json", settings, "chore: version files");

        Assert.Contains("Version source: files", VersionCheck.Run(worktree, null).Message, StringComparison.Ordinal);
        Assert.Contains("Version source: none", VersionCheck.Run(_repo.Root, null).Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.package-template-skipped")]
    public void AScriptWithoutPackagePsd1_IsATemplate_AndDoesNotRun()
    {
        StartRelease(("skills/release-package/scripts/New-ReleasePackage.ps1", FakeScript));

        var (code, data, message) = PackageJson(Worktree);

        Assert.True(code == 0, message);
        Assert.Contains("no package", message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(data!["packages"]!.AsArray());
        Assert.False(Directory.Exists(Path.Combine(Worktree, "skills", "release-package", "dist")));
    }

    [Fact]
    [Trait("AC", "release.package-template-skipped")]
    public void BesideATemplate_TheCopyWithItsPsd1_Runs()
    {
        StartRelease([("skills/release-package/scripts/New-ReleasePackage.ps1", FakeScript), .. PackageScript]);

        var (code, data, message) = PackageJson(Worktree);

        Assert.True(code == 0, message);
        var package = Assert.Single(data!["packages"]!.AsArray())!;
        Assert.EndsWith(Path.Combine("dist", "App-v1.1.0.zip"), package["path"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(Worktree, "skills", "release-package", "dist")));
    }

    [Fact]
    [Trait("AC", "release.start-warns-package")]
    public void Start_ProposesThePackageScriptForAProduct()
    {
        _repo.Git.Run("checkout", "-q", "develop");
        Directory.CreateDirectory(Path.Combine(_repo.Root, "App"));
        _repo.Commit(_repo.Git, "App/App.csproj", "<Project />", "feat: app");
        _repo.Git.Run("checkout", "-q", "main");

        var outcome = ReleaseService.Start(_repo.Root, "1.1.0", Now);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("release-package", outcome.Message, StringComparison.Ordinal);
    }
}
