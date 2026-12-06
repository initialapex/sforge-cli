using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>Setup: machine-local settings at once, shared files through the chore/sforge-setup workshop.</summary>
public class SetupServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    private static Outcome Setup(TempRepo repo, string? exe = @"C:\tools\sforge.exe", bool replace = false, string? glab = null) =>
        SetupService.Run(new SetupOptions(repo.Root, exe, replace, () => glab, Now));

    private static string SetupWorktree(TempRepo repo) => Path.Combine(repo.Root, ".claude", "worktrees", "20261206-sforge-setup");

    [Fact]
    [Trait("AC", "setup.proposes-git-version")]
    public void Setup_ProposesGitVersionForAToolchainWithoutAVersionSource()
    {
        using var repo = new TempRepo();
        Directory.CreateDirectory(Path.Combine(repo.Root, "App"));
        repo.Commit(repo.Git, "App/App.csproj", "<Project />", "app");

        var outcome = Setup(repo);

        var versioning = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(outcome.Data))!["versioning"]!;
        Assert.Equal("git-version", versioning["Propose"]!.GetValue<string>());
        Assert.Contains("msbuild", versioning["Toolchains"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("msbuild", outcome.Message);

        using var plain = new TempRepo();
        var plainData = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(Setup(plain).Data))!;
        Assert.Null(plainData["versioning"]!["Propose"]);
    }

    [Fact]
    public void Setup_InstallsTheLocalSettingsAtOnce()
    {
        using var repo = new TempRepo();

        Assert.Equal(ExitCodes.Ok, Setup(repo).ExitCode);

        var hooksPath = repo.Git.Run("config", "--local", "core.hooksPath").Output;
        Assert.EndsWith("/.git/sforge-hooks", hooksPath);
        Assert.Contains(GitHookScripts.Marker, File.ReadAllText(Path.Combine(hooksPath, "commit-msg")));
        Assert.Equal("C:/tools/sforge.exe", repo.Git.Run("config", "--local", "sforge.exe").Output);
        Assert.Contains("/.claude/worktrees/", File.ReadAllText(Path.Combine(repo.Root, ".git", "info", "exclude")));
    }

    [Fact]
    public void Setup_CommitsTheSharedFilesInTheSetupWorkshop_NotInTheMainCheckout()
    {
        using var repo = new TempRepo();

        var outcome = Setup(repo);

        Assert.Contains("open its merge request", outcome.Message);
        Assert.False(File.Exists(Path.Combine(repo.Root, SforgeConfig.FileName)));
        Assert.Equal(string.Empty, repo.Git.Run("status", "--porcelain").Output);

        var worktree = new GitRunner(SetupWorktree(repo));
        Assert.Equal(SetupService.SetupBranch, worktree.CurrentBranch());
        var committed = worktree.Run("show", "--name-only", "--format=%s%n%b", "HEAD").Output;
        Assert.Contains("chore: set up sforge", committed);
        Assert.Contains("Sforge-Task: 20261206-sforge-setup", committed);
        Assert.Contains(".sforge.json", committed);
        Assert.Contains(".gitignore", committed);
        Assert.Equal(string.Empty, worktree.Run("status", "--porcelain").Output);
        Assert.True(repo.Git.IsAncestor("develop", SetupService.SetupBranch));
    }

    [Fact]
    public void ThePendingSetup_IsAWorkshopAndProvidesTheSettings()
    {
        using var repo = new TempRepo();
        Setup(repo);

        Assert.True(SforgeConfig.IsSetUp(repo.Root));
        var workshops = TaskService.FindWorkshops(repo.Root);
        Assert.Equal("20261206-sforge-setup", Assert.Single(workshops).Id);
        Assert.Equal("pr", workshops[0].Phase);

        // A task can start before the setup is merged.
        var start = TaskService.Start(new StartOptions(repo.Root, "feat", "early", null, null, Now));
        Assert.Equal(ExitCodes.Ok, start.ExitCode);
    }

    [Fact]
    public void Setup_IsIdempotent()
    {
        using var repo = new TempRepo();
        Setup(repo);

        var second = Setup(repo);

        Assert.Equal(ExitCodes.Ok, second.ExitCode);
        Assert.Contains("waiting for its merge request", second.Message);
        Assert.Single(TaskService.FindWorkshops(repo.Root));
    }

    [Fact]
    public void AfterTheMerge_SetupOnlyUpdatesThisMachine()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();

        // The main checkout stays on main; the settings are read from develop in git.
        Assert.False(File.Exists(Path.Combine(repo.Root, SforgeConfig.FileName)));
        Assert.True(SforgeConfig.InRepository(repo.Root));

        var again = Setup(repo, exe: @"C:\new\sforge.exe");
        Assert.Contains("already in the repository", again.Message);
        Assert.Empty(TaskService.FindWorkshops(repo.Root));
        Assert.Equal("C:/new/sforge.exe", repo.Git.Run("config", "--local", "sforge.exe").Output);
    }

    [Fact]
    public void Setup_KeepsExistingGitignoreLines()
    {
        using var repo = new TempRepo();
        repo.Commit(repo.Git, ".gitignore", "bin/\nobj/", "ignore build output");
        repo.Git.Run("branch", "-f", "develop", "main");

        Setup(repo);

        var lines = File.ReadAllLines(Path.Combine(SetupWorktree(repo), ".gitignore"));
        Assert.Equal("bin/", lines[0]);
        Assert.Equal("obj/", lines[1]);
        Assert.Contains("/.claude/worktrees/", lines);
        Assert.Contains(".sforge/", lines);
    }

    [Fact]
    public void Setup_StopsWhenAnotherHooksPathIsSet()
    {
        using var repo = new TempRepo();
        repo.Git.Run("config", "core.hooksPath", ".husky");

        var outcome = Setup(repo);

        Assert.Equal(ExitCodes.NeedsConfirmation, outcome.ExitCode);
        Assert.Equal(".husky", repo.Git.Run("config", "core.hooksPath").Output);
        Assert.Null(SforgeConfig.SetupWorkshop(repo.Root));

        Assert.Equal(ExitCodes.Ok, Setup(repo, replace: true).ExitCode);
        Assert.EndsWith("/sforge-hooks", repo.Git.Run("config", "core.hooksPath").Output);
    }

    [Fact]
    public void AnOldGithooksPath_IsReplacedWithoutAsking()
    {
        using var repo = new TempRepo();
        repo.Git.Run("config", "core.hooksPath", ".githooks");

        Assert.Equal(ExitCodes.Ok, Setup(repo).ExitCode);
        Assert.EndsWith("/sforge-hooks", repo.Git.Run("config", "core.hooksPath").Output);
    }

    [Fact]
    public void Setup_DetectsLanguagesAndPlatform()
    {
        using var repo = new TempRepo();
        repo.Commit(repo.Git, "App.csproj", "<Project />", "add project");
        repo.Commit(repo.Git, "main.c", "int main(void){return 0;}", "add firmware");
        repo.Git.Run("branch", "-f", "develop", "main");
        repo.Git.Run("remote", "add", "origin", "https://github.com/example/app.git");

        Setup(repo);

        var config = SforgeConfig.Load(SetupWorktree(repo));
        Assert.Equal("github", config.Platform);
        Assert.Equal(["c", "csharp"], config.Languages);
    }

    [Fact]
    public void WithoutABaseBranch_NoWorkshopIsCreated()
    {
        using var repo = new TempRepo(withDevelop: false);

        var outcome = Setup(repo);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("'develop' exists neither locally nor on 'origin'", outcome.Message);
        Assert.Null(SforgeConfig.SetupWorkshop(repo.Root));
    }
}
