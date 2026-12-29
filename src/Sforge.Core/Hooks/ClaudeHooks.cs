using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Guard;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Hooks;

/// <summary>
/// Entry points for Claude Code hooks. A hook must never break the session: on any internal
/// error it allows the action and stays silent (the server and CI layers still apply, T0-2c).
/// </summary>
public static class ClaudeHooks
{
    /// <summary>
    /// PreToolUse for Bash and PowerShell: returns the hook output JSON that asks the developer
    /// to confirm a class A command, or null when the command may run.
    /// </summary>
    public static string? PreToolUse(string inputJson)
    {
        try
        {
            var input = JsonNode.Parse(inputJson);
            var toolName = input?["tool_name"]?.GetValue<string>();
            if (toolName is not ("Bash" or "PowerShell"))
            {
                return null;
            }

            var command = input?["tool_input"]?["command"]?.GetValue<string>();
            var cwd = input?["cwd"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            // T7-3: most commands contain no word that a rule looks at; skip them without starting git.
            if (!GuardRules.MayMatch(command))
            {
                return null;
            }

            var findings = GuardRules.Classify(command, cwd, ContextFor, toolName == "Bash" ? ShellKind.Bash : ShellKind.PowerShell);
            return findings.Count == 0 ? null : AskJson(findings);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the guard context from the folder where the command runs. Settings that cannot be read are part of the
    /// context, not an exception: the exception would lose the findings of the whole line and let it run.
    /// </summary>
    public static GuardContext ContextFor(string? cwd)
    {
        var context = new GuardContext(new SforgeConfig().ProtectedBranches, null);
        try
        {
            if (string.IsNullOrEmpty(cwd))
            {
                return context;
            }

            // Git also pushes from a .git folder and from a bare repository, which have no top folder to find. From a
            // folder outside every repository it pushes nothing.
            if (RepoLocation.Find(cwd) is not { } location)
            {
                return context with { RepositoryKnown = !new GitRunner(cwd).TryRun("rev-parse", "--git-dir").Success };
            }

            context = context with { CurrentBranch = new GitRunner(cwd).CurrentBranch() };
            return context with { ProtectedBranches = SforgeConfig.Locate(location).ProtectedBranches };
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Win32Exception: git cannot start in a folder that this user may not open.
            return context with { SettingsError = e.Message };
        }
    }

    public static string AskJson(IReadOnlyList<GuardFinding> findings)
    {
        var reason = "sforge: this is a class A action (irreversible or outward-facing) and needs the developer's confirmation. "
                     + string.Join(" ", findings.Select(f => $"[{f.Rule}] {f.Reason}"));
        var output = new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["permissionDecision"] = "ask",
                ["permissionDecisionReason"] = reason,
            },
        };
        return output.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>Notification types that wait for the developer (Claude Code 2.1.337 also sends idle_prompt).</summary>
    public static readonly IReadOnlyList<string> WaitingNotifications = ["permission_prompt", "elicitation_dialog"];

    /// <summary>
    /// The <c>state</c> hook: writes the state of the hook's session (<c>session_id</c>) in the workshop that contains
    /// its <c>cwd</c>; idle counts a finished turn. Does nothing outside a workshop (session-state).
    /// </summary>
    public static void RecordState(string inputJson, AgentState state, Func<string, string?> env, DateTimeOffset now) =>
        Record(inputJson, state, env, now, turnEnded: state == AgentState.Idle);

    /// <summary>
    /// The SessionStart hook's part of session-state: the session's file exists (idle) from its start, and a turn that
    /// is already running keeps its state.
    /// </summary>
    /// <param name="startedAt">When the hook process started, not when it writes.</param>
    public static void RecordSessionStart(string inputJson, Func<string, string?> env, DateTimeOffset startedAt) =>
        Record(inputJson, AgentState.Idle, env, startedAt, turnEnded: false, keep: (current, source) =>
            // Compaction happens in the middle of a turn: the session goes on, it does not start.
            source == "compact"
            // A state written after this hook started is newer than the start; an older one is from a process that ended.
            || (current.State != SessionStates.ToKey(AgentState.Idle) && current.UpdatedAt > startedAt));

    /// <summary><c>sforge state set</c>: the state of the calling session, by <c>CLAUDE_CODE_SESSION_ID</c>.</summary>
    public static void SetState(string cwd, AgentState state, Func<string, string?> env, DateTimeOffset now)
    {
        var input = new JsonObject { ["cwd"] = cwd, ["session_id"] = env("CLAUDE_CODE_SESSION_ID") ?? "manual" };
        Record(input.ToJsonString(), state, env, now, turnEnded: false);
    }

    /// <param name="keep">Given the session's current state and the input's <c>source</c>: true leaves the file as it is.</param>
    private static void Record(
        string inputJson,
        AgentState state,
        Func<string, string?> env,
        DateTimeOffset now,
        bool turnEnded,
        Func<SessionState, string?, bool>? keep = null)
    {
        try
        {
            var input = JsonNode.Parse(inputJson);

            // A hook inside a subagent carries its parent's session_id with the subagent's own agent_type; only the
            // session's own events write its record. agent_type without agent_id is the session's own (claude --agent).
            if (!string.IsNullOrEmpty(input?["agent_id"]?.GetValue<string>()))
            {
                return;
            }

            var workshop = FindWorkshop(input?["cwd"]?.GetValue<string>() ?? Environment.CurrentDirectory);
            if (workshop is null)
            {
                return;
            }

            // Only a question to the developer makes a session wait; an idle reminder after its turn does not.
            if (state == AgentState.Waiting
                && input?["notification_type"]?.GetValue<string>() is { } type
                && !WaitingNotifications.Contains(type))
            {
                return;
            }

            var sessionId = input?["session_id"]?.GetValue<string>();
            sessionId = string.IsNullOrWhiteSpace(sessionId) ? "unknown" : sessionId;
            if (keep is not null
                && SessionStates.Load(workshop, sessionId) is { } current
                && keep(current, input?["source"]?.GetValue<string>()))
            {
                return;
            }

            var role = RoleOf(env, input?["agent_type"]?.GetValue<string>());
            SessionStates.Write(workshop, sessionId, role, state, now, turnEnded);
        }
        catch (Exception)
        {
            // A state update is best effort and must not disturb the session.
        }
    }

    /// <summary>The session's role: <c>SFORGE_ROLE</c>, else its agent without the plugin prefix, else the lead.</summary>
    public static string RoleOf(Func<string, string?> env, string? agentType)
    {
        var role = env(Meeting.Participants.RoleVariable);
        if (!string.IsNullOrWhiteSpace(role))
        {
            return role.Trim();
        }

        if (string.IsNullOrWhiteSpace(agentType))
        {
            return Meeting.Participants.Lead;
        }

        var colon = agentType.LastIndexOf(':');
        return colon >= 0 ? agentType[(colon + 1)..] : agentType;
    }

    /// <summary>The workshop whose worktree contains <paramref name="directory"/>, or null.</summary>
    public static Workshop? FindWorkshop(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return null;
        }

        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return null;
        }

        var workshop = new Workshop(location.WorktreeTop);
        return workshop.IsWorkshop ? workshop : null;
    }

    /// <summary>Reads the <c>cwd</c> field of a hook input, falling back to the process folder.</summary>
    public static string CwdOf(string inputJson)
    {
        try
        {
            return JsonNode.Parse(inputJson)?["cwd"]?.GetValue<string>() ?? Environment.CurrentDirectory;
        }
        catch (JsonException)
        {
            return Environment.CurrentDirectory;
        }
    }
}
