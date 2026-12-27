using System.Text.Json.Nodes;
using Sforge.Core.Hooks;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>What a SessionStart does to the state that the session already has.</summary>
public class SessionStartStateTests
{
    private const string Session = "S";

    private static readonly DateTimeOffset T0 = MeetingWorkshop.Now;

    private static string Input(MeetingWorkshop w, string? source = null)
    {
        var input = new JsonObject { ["cwd"] = w.Worktree, ["session_id"] = Session };
        if (source is not null)
        {
            input["source"] = source;
        }

        return input.ToJsonString();
    }

    /// <summary>A role that finished one turn and then reached <paramref name="state"/> at <paramref name="at"/>.</summary>
    private static void FinishATurnThenReach(MeetingWorkshop w, string state, DateTimeOffset at)
    {
        var role = MeetingWorkshop.AsRole("ui-ux");
        ClaudeHooks.RecordState(Input(w), AgentState.Idle, role, T0);
        if (state != "idle")
        {
            ClaudeHooks.RecordState(Input(w), Enum.Parse<AgentState>(state, ignoreCase: true), role, at);
        }
    }

    private static void AssertSession(MeetingWorkshop w, string expectedState)
    {
        var session = SessionStates.Load(new Workshop(w.Worktree), Session)!;
        Assert.Equal(expectedState, session.State);
        Assert.Equal("ui-ux", session.Role);
        Assert.Equal(1, session.Stops);
    }

    [Theory]
    [Trait("AC", "session-state.compact-mid-turn")]
    [InlineData("running")]
    [InlineData("waiting")]
    [InlineData("idle")]
    public void Compact_KeepsTheStateOfTheSession(string state)
    {
        using var w = new MeetingWorkshop();
        FinishATurnThenReach(w, state, T0.AddMinutes(1));

        ClaudeHooks.RecordSessionStart(Input(w, "compact"), MeetingWorkshop.AsRole("ui-ux"), T0.AddMinutes(5));

        AssertSession(w, state);
    }

    [Theory]
    [Trait("AC", "session-state.late-session-start")]
    [InlineData("resume", "running")]
    [InlineData("resume", "waiting")]
    [InlineData("startup", "running")]
    public void SessionStart_KeepsAStateWrittenAfterItsHookStarted(string source, string state)
    {
        using var w = new MeetingWorkshop();
        FinishATurnThenReach(w, state, T0.AddMinutes(2));

        ClaudeHooks.RecordSessionStart(Input(w, source), MeetingWorkshop.AsRole("ui-ux"), T0.AddMinutes(1));

        AssertSession(w, state);
    }

    [Theory]
    [Trait("AC", "session-state.late-session-start")]
    [InlineData("running")]
    [InlineData("waiting")]
    public void SessionStart_ClearsTheStateThatADeadProcessLeft(string state)
    {
        using var w = new MeetingWorkshop();
        FinishATurnThenReach(w, state, T0.AddMinutes(1));

        ClaudeHooks.RecordSessionStart(Input(w, "resume"), MeetingWorkshop.AsRole("ui-ux"), T0.AddMinutes(2));

        AssertSession(w, "idle");
    }
}
