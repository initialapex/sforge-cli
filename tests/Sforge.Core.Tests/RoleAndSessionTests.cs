using System.Text.Json.Nodes;
using Sforge.Core.Hooks;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class RoleAndSessionTests
{
    private static readonly DateTimeOffset T0 = MeetingWorkshop.Now;

    [Fact]
    [Trait("AC", "meeting.roles-merge")]
    public void RoleList_MergesProjectDefinitionsOverTheBuiltInRoles()
    {
        using var w = new MeetingWorkshop();
        w.SetRoles("""
            { "definitions": {
                "implementer": { "phases": [] },
                "fw-impl": { "agent": "fw-impl", "access": "code", "model": "sonnet", "phases": ["implement"] } } }
            """);

        var outcome = RoleCommands.List(w.Worktree);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var roles = MeetingWorkshop.DataOf(outcome)["roles"]!.AsArray().ToDictionary(r => r!["name"]!.GetValue<string>(), r => r!);
        AssertRole(roles["implementer"], "sforge:implementer", "code", null, []);
        AssertRole(roles["verifier"], "sforge:verifier", "read", null, ["verify"]);
        AssertRole(roles["ui-ux"], "sforge:ui-ux", "scratch", null, ["spec"]);
        AssertRole(roles["fw-impl"], "fw-impl", "code", "sonnet", ["implement"]);
    }

    private static void AssertRole(JsonNode role, string agent, string access, string? model, string[] phases)
    {
        Assert.Equal(agent, role["agent"]!.GetValue<string>());
        Assert.Equal(access, role["access"]!.GetValue<string>());
        Assert.Equal(model, role["model"]?.GetValue<string>());
        Assert.Equal(phases, role["phases"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray());
    }

    [Fact]
    [Trait("AC", "meeting.roles-merge")]
    public void RoleList_NamesTheRoleAndFieldOfABadDefinition()
    {
        using var w = new MeetingWorkshop();
        w.SetRoles("""{ "definitions": { "verifier": { "access": "write" }, "fw-review": { "access": "read" } } }""");

        var outcome = RoleCommands.List(w.Worktree);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("verifier", outcome.Message);
        Assert.Contains("access", outcome.Message);
        Assert.Contains("fw-review", outcome.Message);
        Assert.Contains("agent", outcome.Message);
    }

    private static string HookInput(string cwd, string sessionId, string? agentType = null)
    {
        var input = new JsonObject { ["session_id"] = sessionId, ["cwd"] = cwd };
        if (agentType is not null)
        {
            input["agent_type"] = agentType;
        }

        return input.ToJsonString();
    }

    private static JsonNode SessionFile(MeetingWorkshop w, string sessionId) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(w.Worktree, ".sforge", "sessions", sessionId + ".json")))!;

    [Fact]
    [Trait("AC", "workshop.session-state")]
    public void StateHook_WritesOneFilePerSessionWithItsRole()
    {
        using var w = new MeetingWorkshop();

        ClaudeHooks.RecordState(HookInput(w.Worktree, "A"), AgentState.Running, MeetingWorkshop.AsRole("ui-ux"), T0);
        ClaudeHooks.RecordState(HookInput(w.Worktree, "B", "sforge:verifier"), AgentState.Idle, MeetingWorkshop.Lead, T0);
        ClaudeHooks.RecordState(HookInput(w.Worktree, "L"), AgentState.Idle, MeetingWorkshop.Lead, T0);

        var a = SessionFile(w, "A");
        Assert.Equal("ui-ux", a["role"]!.GetValue<string>());
        Assert.Equal("running", a["state"]!.GetValue<string>());
        Assert.Equal(T0, a["updatedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal("verifier", SessionFile(w, "B")["role"]!.GetValue<string>());
        Assert.Equal("idle", SessionFile(w, "B")["state"]!.GetValue<string>());
        Assert.Equal("lead", SessionFile(w, "L")["role"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(w.Worktree, ".sforge", "state.json")));
    }

    [Theory]
    [Trait("AC", "workshop.session-state")]
    [InlineData("idle", "idle", "idle")]
    [InlineData("idle", "running", "running")]
    [InlineData("running", "waiting", "waiting")]
    [InlineData("waiting", "idle", "waiting")]
    public void List_ShowsTheMostUrgentSessionState(string first, string second, string expected)
    {
        using var w = new MeetingWorkshop();
        ClaudeHooks.RecordState(HookInput(w.Worktree, "S1"), Enum.Parse<AgentState>(first, true), MeetingWorkshop.AsRole("ui-ux"), T0);
        ClaudeHooks.RecordState(HookInput(w.Worktree, "S2"), Enum.Parse<AgentState>(second, true), MeetingWorkshop.AsRole("implementer"), T0);

        var outcome = TaskService.List(w.Repo.Root);

        var workshop = Assert.Single(MeetingWorkshop.DataOf(outcome)["workshops"]!.AsArray())!;
        Assert.Equal(expected, workshop["state"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "workshop.session-state")]
    public void SessionStartHook_WritesTheSessionFileAtOnce()
    {
        using var w = new MeetingWorkshop();

        ClaudeHooks.RecordSessionStart(HookInput(w.Worktree, "C"), MeetingWorkshop.AsRole("implementer"), T0);

        var c = SessionFile(w, "C");
        Assert.Equal("implementer", c["role"]!.GetValue<string>());
        Assert.Equal("idle", c["state"]!.GetValue<string>());
    }

    /// <summary>
    /// A hook input that Claude Code 2.1.358 sends from inside a subagent: the session id of the session that spawned it,
    /// with the subagent's own agent_id and agent_type.
    /// </summary>
    private static string SubagentInput(string cwd, string sessionId, string? source = null)
    {
        var input = new JsonObject
        {
            ["session_id"] = sessionId,
            ["cwd"] = cwd,
            ["agent_id"] = "a6a3d06b0557e659f",
            ["agent_type"] = "sforge:implementer",
        };
        if (source is not null)
        {
            input["source"] = source;
        }

        return input.ToJsonString();
    }

    [Fact]
    [Trait("AC", "session-role.subagent-compact")]
    public void SubagentCompaction_WritesNoRecordForASessionWithoutOne()
    {
        using var w = new MeetingWorkshop();

        ClaudeHooks.RecordSessionStart(SubagentInput(w.Worktree, "L", "compact"), MeetingWorkshop.Lead, T0);

        Assert.Null(SessionStates.Load(new Workshop(w.Worktree), "L"));

        ClaudeHooks.RecordState(HookInput(w.Worktree, "L"), AgentState.Running, MeetingWorkshop.Lead, T0.AddMinutes(1));
        Assert.Equal("lead", SessionFile(w, "L")["role"]!.GetValue<string>());
    }

    [Theory]
    [Trait("AC", "session-role.subagent-keeps-record")]
    [InlineData(null, "lead", "running")]
    [InlineData(null, "lead", "waiting")]
    [InlineData(null, "lead", "idle")]
    [InlineData(null, "lead", "session-start")]
    [InlineData("sforge:ui-ux", "ui-ux", "running")]
    [InlineData("sforge:ui-ux", "ui-ux", "waiting")]
    [InlineData("sforge:ui-ux", "ui-ux", "idle")]
    [InlineData("sforge:ui-ux", "ui-ux", "session-start")]
    public void SubagentHook_KeepsTheRecordOfItsSession(string? sessionAgent, string role, string hook)
    {
        using var w = new MeetingWorkshop();
        // One finished turn, then a state that differs from the one the subagent's hook would write.
        var state = hook == "running" ? AgentState.Waiting : AgentState.Running;
        ClaudeHooks.RecordState(HookInput(w.Worktree, "S", sessionAgent), AgentState.Idle, MeetingWorkshop.Lead, T0);
        ClaudeHooks.RecordState(HookInput(w.Worktree, "S", sessionAgent), state, MeetingWorkshop.Lead, T0.AddMinutes(1));

        if (hook == "session-start")
        {
            ClaudeHooks.RecordSessionStart(SubagentInput(w.Worktree, "S", "startup"), MeetingWorkshop.Lead, T0.AddMinutes(2));
        }
        else
        {
            ClaudeHooks.RecordState(
                SubagentInput(w.Worktree, "S"), Enum.Parse<AgentState>(hook, ignoreCase: true), MeetingWorkshop.Lead, T0.AddMinutes(2));
        }

        var session = SessionStates.Load(new Workshop(w.Worktree), "S")!;
        Assert.Equal(role, session.Role);
        Assert.Equal(SessionStates.ToKey(state), session.State);
        Assert.Equal(1, session.Stops);
    }

    private static string EditInput(string cwd, string filePath) =>
        new JsonObject
        {
            ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = "Edit",
            ["cwd"] = cwd,
            ["tool_input"] = new JsonObject { ["file_path"] = filePath, ["old_string"] = "a", ["new_string"] = "b" },
        }.ToJsonString();

    private static string? Decision(string? output) =>
        output is null ? null : JsonNode.Parse(output)!["hookSpecificOutput"]!["permissionDecision"]!.GetValue<string>();

    [Fact]
    [Trait("AC", "meeting.role-access")]
    public void PreEdit_RefusesEditsOutsideTheRoleAccess()
    {
        using var w = new MeetingWorkshop();
        var source = Path.Combine(w.Worktree, "src", "App.cs");
        var scratch = Path.Combine(w.Worktree, ".sforge", "scratch", "mockup.html");

        var verifier = RoleAccessCheck.PreEdit(EditInput(w.Worktree, source), MeetingWorkshop.AsRole("verifier"));
        Assert.Equal("deny", Decision(verifier));
        var reason = JsonNode.Parse(verifier!)!["hookSpecificOutput"]!["permissionDecisionReason"]!.GetValue<string>();
        Assert.Contains("verifier", reason);
        Assert.Contains("read", reason);

        Assert.Null(RoleAccessCheck.PreEdit(EditInput(w.Worktree, scratch), MeetingWorkshop.AsRole("ui-ux")));
        Assert.Equal("deny", Decision(RoleAccessCheck.PreEdit(EditInput(w.Worktree, source), MeetingWorkshop.AsRole("ui-ux"))));
        Assert.Null(RoleAccessCheck.PreEdit(EditInput(w.Worktree, source), MeetingWorkshop.AsRole("implementer")));
        Assert.Null(RoleAccessCheck.PreEdit(EditInput(w.Worktree, source), MeetingWorkshop.Lead));
    }
}
