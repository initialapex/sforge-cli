using Sforge.Core.Config;
using Sforge.Core.Setup;

namespace Sforge.Core.Tests;

public class SetupServiceTests
{
    [Fact]
    public void Setup_CreatesConfigGitignoreAndHooks()
    {
        using var repo = new TempRepo();

        var outcome = SetupService.Run(new SetupOptions(repo.Root, @"C:\tools\sforge.exe", false));

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.True(SforgeConfig.Exists(repo.Root));
        var gitignore = File.ReadAllText(Path.Combine(repo.Root, ".gitignore"));
        Assert.Contains("/.claude/worktrees/", gitignore);
        Assert.Contains(".sforge/", gitignore);
        Assert.Contains(GitHookScripts.Marker, File.ReadAllText(Path.Combine(repo.Root, ".githooks", "commit-msg")));
        Assert.EndsWith("/.githooks", repo.Git.Run("config", "--local", "core.hooksPath").Output);
        Assert.Equal("C:/tools/sforge.exe", repo.Git.Run("config", "--local", "sforge.exe").Output);
    }

    [Fact]
    public void Setup_IsIdempotent()
    {
        using var repo = new TempRepo();
        SetupService.Run(new SetupOptions(repo.Root, @"C:\tools\sforge.exe", false));
        var gitignore = File.ReadAllText(Path.Combine(repo.Root, ".gitignore"));
        var config = File.ReadAllText(SforgeConfig.PathFor(repo.Root));

        var second = SetupService.Run(new SetupOptions(repo.Root, @"C:\tools\sforge.exe", false));

        Assert.Equal(ExitCodes.Ok, second.ExitCode);
        Assert.Contains("already set up", second.Message);
        Assert.Equal(gitignore, File.ReadAllText(Path.Combine(repo.Root, ".gitignore")));
        Assert.Equal(config, File.ReadAllText(SforgeConfig.PathFor(repo.Root)));
    }

    [Fact]
    public void Setup_KeepsExistingGitignoreLines()
    {
        using var repo = new TempRepo();
        File.WriteAllText(Path.Combine(repo.Root, ".gitignore"), "bin/\nobj/");

        SetupService.Run(new SetupOptions(repo.Root, null, false));

        var lines = File.ReadAllLines(Path.Combine(repo.Root, ".gitignore"));
        Assert.Equal("bin/", lines[0]);
        Assert.Equal("obj/", lines[1]);
        Assert.Contains("/.claude/worktrees/", lines);
    }

    [Fact]
    public void Setup_StopsWhenAnotherHooksPathIsSet()
    {
        using var repo = new TempRepo();
        repo.Git.Run("config", "core.hooksPath", ".husky");

        var outcome = SetupService.Run(new SetupOptions(repo.Root, null, false));

        Assert.Equal(ExitCodes.NeedsConfirmation, outcome.ExitCode);
        Assert.False(SforgeConfig.Exists(repo.Root));
        Assert.Equal(".husky", repo.Git.Run("config", "core.hooksPath").Output);

        var replaced = SetupService.Run(new SetupOptions(repo.Root, null, true));
        Assert.Equal(ExitCodes.Ok, replaced.ExitCode);
        Assert.EndsWith("/.githooks", repo.Git.Run("config", "core.hooksPath").Output);
    }

    [Fact]
    public void Setup_DetectsLanguagesAndPlatform()
    {
        using var repo = new TempRepo();
        repo.Commit(repo.Git, "App.csproj", "<Project />", "add project");
        repo.Commit(repo.Git, "main.c", "int main(void){return 0;}", "add firmware");
        repo.Git.Run("remote", "add", "origin", "https://github.com/example/app.git");

        SetupService.Run(new SetupOptions(repo.Root, null, false));

        var config = SforgeConfig.Load(repo.Root);
        Assert.Equal("github", config.Platform);
        Assert.Equal(["c", "csharp"], config.Languages);
    }

    [Fact]
    public void Setup_WarnsWhenTheBaseBranchIsMissing()
    {
        using var repo = new TempRepo(withDevelop: false);

        var outcome = SetupService.Run(new SetupOptions(repo.Root, null, false));

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("'develop' does not exist", outcome.Message);
    }
}
