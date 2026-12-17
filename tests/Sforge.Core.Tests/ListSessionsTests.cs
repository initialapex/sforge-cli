using System.Text.Json.Nodes;
using Sforge.Core.Hooks;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>The sessions of a workshop in the JSON output of <c>sforge list</c>; the state files are written by the hooks.</summary>
public class ListSessionsTests
{
    private static readonly DateTimeOffset T0 = MeetingWorkshop.Now;

    private static readonly DateTimeOffset T5 = T0.AddMinutes(5);

    /// <summary>A role waits for the developer at T0; the lead ends its turn five minutes later.</summary>
    private static void WaitingRoleThenIdleLead(MeetingWorkshop w)
    {
        ClaudeHooks.RecordState(HookInput(w, "session-a"), AgentState.Waiting, MeetingWorkshop.AsRole("ui-ux"), T0);
        ClaudeHooks.RecordState(HookInput(w, "session-b"), AgentState.Idle, MeetingWorkshop.Lead, T5);
    }

    private static string HookInput(MeetingWorkshop w, string sessionId) =>
        new JsonObject { ["session_id"] = sessionId, ["cwd"] = w.Worktree }.ToJsonString();

    private static JsonObject ListedWorkshop(MeetingWorkshop w)
    {
        var outcome = TaskService.List(w.Repo.Root);
        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        return Assert.Single(MeetingWorkshop.DataOf(outcome)["workshops"]!.AsArray())!.AsObject();
    }

    private static JsonArray SessionsOf(JsonObject workshop) => Assert.IsType<JsonArray>(workshop["sessions"]);

    private static void AssertSession(JsonNode? session, string id, string role, string state, DateTimeOffset updatedAt)
    {
        var fields = session!.AsObject();
        Assert.Equal(["id", "role", "state", "updatedAt"], fields.Select(f => f.Key));
        Assert.Equal(id, fields["id"]!.GetValue<string>());
        Assert.Equal(role, fields["role"]!.GetValue<string>());
        Assert.Equal(state, fields["state"]!.GetValue<string>());
        Assert.Equal(updatedAt, fields["updatedAt"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    [Trait("AC", "list-sessions.each-session")]
    public void List_GivesEachSessionItsOwnStateNewestFirst()
    {
        using var w = new MeetingWorkshop();
        WaitingRoleThenIdleLead(w);

        var sessions = SessionsOf(ListedWorkshop(w));

        Assert.Equal(2, sessions.Count);
        AssertSession(sessions[0], "session-b", "lead", "idle", T5);
        AssertSession(sessions[1], "session-a", "ui-ux", "waiting", T0);
    }

    [Fact]
    [Trait("AC", "list-sessions.old-fields")]
    public void List_KeepsTheFieldsOfOlderReaders()
    {
        using var w = new MeetingWorkshop();
        WaitingRoleThenIdleLead(w);

        var workshop = ListedWorkshop(w);

        Assert.Equal(
            ["id", "title", "type", "phase", "branch", "path", "state", "stateUpdatedAt", "sessions", "progress"],
            workshop.Select(f => f.Key));
        Assert.Equal("waiting", workshop["state"]!.GetValue<string>());
        Assert.Equal(T5, workshop["stateUpdatedAt"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    [Trait("AC", "list-sessions.no-sessions")]
    public void List_GivesAnEmptyArrayForAWorkshopWithoutSessions()
    {
        using var w = new MeetingWorkshop();

        var workshop = ListedWorkshop(w);

        Assert.Empty(SessionsOf(workshop));
        Assert.Equal("idle", workshop["state"]!.GetValue<string>());
        Assert.Null(workshop["stateUpdatedAt"]);
    }

    [Fact]
    [Trait("AC", "list-sessions.damaged-file")]
    public void List_LeavesOutASessionFileThatCannotBeRead()
    {
        using var w = new MeetingWorkshop();
        ClaudeHooks.RecordState(HookInput(w, "session-a"), AgentState.Running, MeetingWorkshop.Lead, T0);
        File.WriteAllText(Path.Combine(w.Worktree, ".sforge", "sessions", "session-x.json"), "{ \"sessionId\": ");

        var session = Assert.Single(SessionsOf(ListedWorkshop(w)));

        AssertSession(session, "session-a", "lead", "running", T0);
    }
}
