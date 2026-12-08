using System.Text.Json.Nodes;
using Sforge.Core.Hooks;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class SessionNotificationTests
{
    private static string Input(string worktree, string sessionId, string? type) =>
        new JsonObject { ["cwd"] = worktree, ["session_id"] = sessionId, ["notification_type"] = type }.ToJsonString();

    [Theory]
    [InlineData("permission_prompt", "waiting")]
    [InlineData("elicitation_dialog", "waiting")]
    [InlineData("idle_prompt", "idle")]
    [InlineData(null, "waiting")]
    public void Notification_WaitsOnlyForAQuestionToTheDeveloper(string? type, string expected)
    {
        using var w = new MeetingWorkshop();
        var env = MeetingWorkshop.Env(("SFORGE_ROLE", "ui-ux"));
        ClaudeHooks.RecordState(Input(w.Worktree, "S", null), AgentState.Idle, env, MeetingWorkshop.Now);

        ClaudeHooks.RecordState(Input(w.Worktree, "S", type), AgentState.Waiting, env, MeetingWorkshop.Now.AddMinutes(1));

        Assert.Equal(expected, SessionStates.Load(new Workshop(w.Worktree), "S")!.State);
    }
}
