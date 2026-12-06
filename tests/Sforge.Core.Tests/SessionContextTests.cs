using System.Text.Json.Nodes;
using Sforge.Core.Hooks;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class SessionContextTests
{
    private static string? ContextText(string? json) =>
        json is null ? null : JsonNode.Parse(json)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();

    [Fact]
    public void NothingIsAdded_WhereSforgeIsNotSetUp()
    {
        using var repo = new TempRepo();
        Assert.Null(SessionContext.Build(repo.Root, null));
        Assert.Null(SessionContext.Build(null, null));
    }

    [Fact]
    public void CoreRulesAndUnfinishedWorkshops_AreAddedInTheMainCheckout()
    {
        using var repo = new TempRepo();
        SetupService.Run(new SetupOptions(repo.Root, null, false));
        TaskService.Start(new StartOptions(repo.Root, "feat", "device-refresh", null, null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));

        var text = ContextText(SessionContext.Build(repo.Root, null))!;

        Assert.Contains("/sforge:forge", text);
        Assert.Contains("Class A", text);
        Assert.Contains("20261206-device-refresh (spec)", text);
    }

    [Fact]
    public void TheTaskIsNamed_InsideAWorkshop()
    {
        using var repo = new TempRepo();
        SetupService.Run(new SetupOptions(repo.Root, null, false));
        TaskService.Start(new StartOptions(repo.Root, "fix", "crash", "Crash on start", null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "20261206-crash");

        var text = ContextText(SessionContext.Build(worktree, null))!;

        Assert.Contains("inside the workshop 20261206-crash (fix, phase: spec)", text);
        Assert.Contains("Crash on start", text);
        Assert.Contains(new Workshop(worktree).ReqPath, text);
    }

    [Fact]
    public void TheExecutablePath_IsRefreshedAfterAPluginUpdate()
    {
        using var repo = new TempRepo();
        SetupService.Run(new SetupOptions(repo.Root, @"C:\cache\sforge\1.0\tools\sforge.exe", false));

        SessionContext.Build(repo.Root, @"C:\cache\sforge\1.1\tools\sforge.exe");

        Assert.Equal("C:/cache/sforge/1.1/tools/sforge.exe", repo.Git.Run("config", "--local", "sforge.exe").Output);
    }
}
