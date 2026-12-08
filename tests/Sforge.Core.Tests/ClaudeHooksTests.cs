using System.Text.Json.Nodes;
using Sforge.Core.Hooks;

namespace Sforge.Core.Tests;

public class ClaudeHooksTests
{
    private static string Input(string tool, string command, string? cwd = null) =>
        new JsonObject
        {
            ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = tool,
            ["tool_input"] = new JsonObject { ["command"] = command },
            ["cwd"] = cwd,
        }.ToJsonString();

    [Fact]
    public void PreToolUse_AsksForAClassACommand()
    {
        var output = ClaudeHooks.PreToolUse(Input("Bash", "git push origin develop"));

        Assert.NotNull(output);
        var json = JsonNode.Parse(output)!["hookSpecificOutput"]!;
        Assert.Equal("PreToolUse", json["hookEventName"]!.GetValue<string>());
        Assert.Equal("ask", json["permissionDecision"]!.GetValue<string>());
        Assert.Contains("git-push-protected", json["permissionDecisionReason"]!.GetValue<string>());
    }

    [Fact]
    public void PreToolUse_ChecksPowerShellToo() =>
        Assert.NotNull(ClaudeHooks.PreToolUse(Input("PowerShell", "git push origin main; if ($?) { 'ok' }")));

    [Fact]
    public void PreToolUse_StaysSilentForOtherCommandsAndTools()
    {
        Assert.Null(ClaudeHooks.PreToolUse(Input("Bash", "git status")));
        Assert.Null(ClaudeHooks.PreToolUse(Input("Read", "git push origin develop")));
    }

    [Fact]
    public void PreToolUse_NeverThrowsOnBadInput()
    {
        Assert.Null(ClaudeHooks.PreToolUse("not json"));
        Assert.Null(ClaudeHooks.PreToolUse("{}"));
    }

    [Fact]
    public void PreToolUse_UsesTheBranchOfTheCommandFolder()
    {
        using var repo = new TempRepo();
        repo.Git.Run("checkout", "-q", "develop");

        Assert.NotNull(ClaudeHooks.PreToolUse(Input("Bash", "git push", repo.Root)));

        repo.Git.Run("checkout", "-q", "-b", "feat/x");
        Assert.Null(ClaudeHooks.PreToolUse(Input("Bash", "git push", repo.Root)));
    }
}
