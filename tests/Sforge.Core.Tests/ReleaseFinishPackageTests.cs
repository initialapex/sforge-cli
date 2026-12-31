using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Git;
using Sforge.Core.Release;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>release finish packages a clean checkout of the tag, before anything is pushed, and can run again.</summary>
public sealed class ReleaseFinishPackageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    // Writes the tags of HEAD into dist\App-v<version>.zip, and a second line when it sees the workshop's ignored file.
    private const string PackCmd = "@echo off\r\nif not exist dist mkdir dist\r\n"
        + "git tag --points-at HEAD> dist\\App-v%SFORGE_VERSION%.zip\r\n"
        + "if exist dist\\leftover.txt echo leftover>> dist\\App-v%SFORGE_VERSION%.zip\r\n"
        + "echo Package: %CD%\\dist\\App-v%SFORGE_VERSION%.zip\r\n";

    private const string BrokenCmd = "@echo off\r\necho broken build 1>&2\r\nexit /b 4\r\n";

    private readonly TempRepo _repo = new();
    private GitRunner _origin = null!;

    public void Dispose() => _repo.Dispose();

    private string Worktree => Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-release-v1-1-0");

    private string Packages(string tag) => Path.Combine(_repo.Root, ".sforge", "packages", tag);

    /// <summary>A repository with a package command and a remote, and release/v1.1.0 open; develop is checked out.</summary>
    private void StartRelease(string pack, Action? onDevelop = null)
    {
        _repo.SetUpSforge();
        _repo.Git.Run("tag", "v1.0.0", "main");
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Commit(_repo.Git, ".gitignore", File.ReadAllText(Path.Combine(_repo.Root, ".gitignore")) + "dist/\n", "chore: ignore dist");
        _repo.Commit(_repo.Git, ".sforge.json", File.ReadAllText(Path.Combine(_repo.Root, ".sforge.json"))
            .Replace("\"version\": 1,", "\"version\": 1,\n  \"packageCommand\": \"tools\\\\pack.cmd\","), "chore: package command");
        Directory.CreateDirectory(Path.Combine(_repo.Root, "tools"));
        _repo.Commit(_repo.Git, "tools/pack.cmd", pack, "chore: pack");
        onDevelop?.Invoke();
        _origin = new GitRunner(_repo.AddOrigin());
        var started = ReleaseService.Start(_repo.Root, "1.1.0", Now);
        Assert.True(started.ExitCode == ExitCodes.Ok, started.Message);
    }

    private (int Code, JsonNode? Data, string Message) Finish(params string[] extra)
    {
        var stdout = new StringWriter();
        var code = Program.Run(["release", "finish", .. extra, "--json"], new StringReader(string.Empty), stdout, new StringWriter(), _repo.Root);
        var json = JsonNode.Parse(stdout.ToString())!;
        return (code, json["data"], json["message"]!.GetValue<string>());
    }

    private string Rev(string name) => _repo.Git.Run("rev-parse", name).Output;

    private bool OriginHasTag(string tag) => _origin.TryRun("rev-parse", "--verify", "--quiet", "refs/tags/" + tag).Success;

    private int WorktreeCount() =>
        _repo.Git.Run("worktree", "list", "--porcelain").Output.Split('\n').Count(l => l.StartsWith("worktree ", StringComparison.Ordinal));

    [Fact]
    [Trait("AC", "release.finish-packages-from-tag")]
    public void ThePackage_ComesFromACleanCheckoutOfTheTag_AndOutlivesTheWorkshop()
    {
        StartRelease(PackCmd);
        Directory.CreateDirectory(Path.Combine(Worktree, "dist"));
        File.WriteAllText(Path.Combine(Worktree, "dist", "leftover.txt"), "ignored");

        var (code, data, message) = Finish("--yes");

        Assert.True(code == ExitCodes.Ok, message);
        Assert.False(Directory.Exists(Worktree));
        Assert.Equal(1, WorktreeCount());
        var zip = Path.Combine(Packages("v1.1.0"), "App-v1.1.0.zip");
        Assert.True(File.Exists(zip), message);
        Assert.Equal("v1.1.0", File.ReadAllText(zip).Trim());
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip)));
        var package = Assert.Single(data!["packages"]!.AsArray())!;
        Assert.Equal(Path.GetFullPath(zip), Path.GetFullPath(package["path"]!.GetValue<string>()), ignoreCase: true);
        Assert.Equal(sha, package["sha256"]!.GetValue<string>());
        Assert.Contains(sha, message, StringComparison.Ordinal);
        Assert.Contains(package["path"]!.GetValue<string>(), message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "release.finish-package-submodule")]
    public void ThePackage_SeesTheFilesOfASubmodule()
    {
        // Git refuses a submodule from a local path unless the file protocol is allowed.
        Environment.SetEnvironmentVariable("GIT_ALLOW_PROTOCOL", "file:git:http:https:ssh");
        var library = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "library");
        Directory.CreateDirectory(library);
        var git = new GitRunner(library);
        git.Run("init", "-q", "-b", "main");
        TempRepo.Configure(git);
        _repo.Commit(git, "lib.txt", "library code", "feat: library");
        const string Pack = "@echo off\r\nif not exist dist mkdir dist\r\ncopy /y lib\\lib.txt dist\\App-v%SFORGE_VERSION%.zip >nul || exit /b 6\r\n"
            + "echo Package: %CD%\\dist\\App-v%SFORGE_VERSION%.zip\r\n";
        StartRelease(Pack, () =>
        {
            _repo.Git.Run("submodule", "--quiet", "add", library, "lib");
            _repo.Git.Run("commit", "-q", "-m", "chore: library");
        });

        var (code, _, message) = Finish("--yes");

        Assert.True(code == ExitCodes.Ok, message);
        var zip = Path.Combine(Packages("v1.1.0"), "App-v1.1.0.zip");
        Assert.True(File.Exists(zip), message);
        Assert.Equal("library code", File.ReadAllText(zip));
    }

    [Fact]
    [Trait("AC", "release.finish-package-fails")]
    public void AFailedPackage_PushesNothing_AndARerunMovesTheLocalTagToTheFix()
    {
        StartRelease(BrokenCmd);
        var (originMain, originDevelop, develop) = (_origin.Run("rev-parse", "main").Output, _origin.Run("rev-parse", "develop").Output, Rev("develop"));

        var (code, _, message) = Finish("--yes");

        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains("broken build", message, StringComparison.Ordinal);
        Assert.Contains("nothing was pushed", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("release finish", message, StringComparison.Ordinal);
        Assert.Equal(originMain, _origin.Run("rev-parse", "main").Output);
        Assert.Equal(originDevelop, _origin.Run("rev-parse", "develop").Output);
        Assert.False(OriginHasTag("v1.1.0"));
        Assert.Equal(develop, Rev("develop"));
        Assert.True(Directory.Exists(Worktree));
        Assert.Equal(2, WorktreeCount());

        _repo.Commit(new GitRunner(Worktree), "tools/pack.cmd", PackCmd, "fix: pack");
        var fix = Rev("release/v1.1.0");

        var (planCode, _, plan) = Finish();
        Assert.Equal(ExitCodes.NeedsConfirmation, planCode);
        Assert.Contains("move the local tag v1.1.0", plan, StringComparison.Ordinal);

        var (again, _, done) = Finish("--yes");
        Assert.True(again == ExitCodes.Ok, done);
        Assert.True(_repo.Git.IsAncestor(fix, "v1.1.0"));
        Assert.Equal(Rev("v1.1.0"), _origin.Run("rev-parse", "v1.1.0").Output);
        Assert.True(_origin.IsAncestor("v1.1.0", "main"));
        Assert.True(_origin.IsAncestor("v1.1.0", "develop"));
        Assert.Equal("v1.1.0", File.ReadAllText(Path.Combine(Packages("v1.1.0"), "App-v1.1.0.zip")).Trim());
    }

    [Fact]
    [Trait("AC", "release.finish-rerun-keeps-tag")]
    public void ARerunWithoutNewCommits_KeepsTheTagAndTheMerge()
    {
        // The package needs a file outside the repository, like an SDK that is not installed yet.
        var sdk = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "sdk.txt");
        StartRelease(PackCmd.Replace("@echo off\r\n", $"@echo off\r\nif not exist \"{sdk}\" exit /b 5\r\n", StringComparison.Ordinal));

        Assert.Equal(ExitCodes.Error, Finish("--yes").Code);
        var (tag, main) = (Rev("refs/tags/v1.1.0"), Rev("main"));

        File.WriteAllText(sdk, "installed");
        var (code, _, message) = Finish("--yes");

        Assert.True(code == ExitCodes.Ok, message);
        Assert.Equal(tag, Rev("refs/tags/v1.1.0"));
        Assert.Equal(main, Rev("main"));
        Assert.Equal(tag, _origin.Run("rev-parse", "refs/tags/v1.1.0").Output);
    }

    [Theory]
    [Trait("AC", "release.finish-pushed-tag")]
    [InlineData(true, "never moved")]
    [InlineData(false, "Could not ask origin")]
    public void ATagThatIsOrMayBePushed_IsNotMoved(bool online, string reason)
    {
        StartRelease(BrokenCmd);
        Assert.Equal(ExitCodes.Error, Finish("--yes").Code);
        if (online)
        {
            _repo.Git.Run("push", "-q", "origin", "v1.1.0");
        }
        else
        {
            _repo.Git.Run("remote", "set-url", "origin", Path.Combine(Path.GetDirectoryName(_repo.Root)!, "missing.git"));
        }

        _repo.Commit(new GitRunner(Worktree), "tools/pack.cmd", PackCmd, "fix: pack");
        var (tag, main) = (Rev("refs/tags/v1.1.0"), Rev("main"));

        foreach (var arguments in new[] { Array.Empty<string>(), ["--yes"] })
        {
            var (code, _, message) = Finish(arguments);
            Assert.Equal(ExitCodes.Error, code);
            Assert.Contains(reason, message, StringComparison.Ordinal);
            Assert.Equal(tag, Rev("refs/tags/v1.1.0"));
            Assert.Equal(main, Rev("main"));
        }
    }

    [Fact]
    [Trait("AC", "release.finish-hotfix")]
    public void AHotfix_IsPackagedFromItsTag()
    {
        StartRelease(PackCmd);
        var (released, _, releaseMessage) = Finish("--yes");
        Assert.True(released == ExitCodes.Ok, releaseMessage);
        TaskService.Start(new StartOptions(_repo.Root, "hotfix", "crash", null, "1.1.1", Now));
        var hotfix = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-crash");
        _repo.Commit(new GitRunner(hotfix), "CHANGELOG.md", File.ReadAllText(Path.Combine(hotfix, "CHANGELOG.md"))
            .Replace("# Changelog\n", "# Changelog\n\n## v1.1.1 (2026-12-07)\n\n- No crash\n"), "fix: crash on start");

        var (code, _, message) = Finish("--yes");

        Assert.True(code == ExitCodes.Ok, message);
        Assert.True(_origin.IsAncestor("v1.1.1", "main"));
        Assert.True(_origin.IsAncestor("v1.1.1", "develop"));
        var zip = Path.Combine(Packages("v1.1.1"), "App-v1.1.1.zip");
        Assert.True(File.Exists(zip), message);
        Assert.Equal("v1.1.1", File.ReadAllText(zip).Trim());
    }
}
