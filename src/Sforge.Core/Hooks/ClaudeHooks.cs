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

            // Only a push needs the repository context (current branch, protected branches).
            var context = command.Contains("push", StringComparison.OrdinalIgnoreCase)
                ? ContextFor(cwd)
                : new GuardContext(new SforgeConfig().ProtectedBranches, null);
            var findings = GuardRules.Classify(command, context);
            return findings.Count == 0 ? null : AskJson(findings);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Builds the guard context from the folder where the command runs.</summary>
    public static GuardContext ContextFor(string? cwd)
    {
        if (string.IsNullOrEmpty(cwd))
        {
            return new GuardContext(new SforgeConfig().ProtectedBranches, null);
        }

        var location = RepoLocation.Find(cwd);
        if (location is null)
        {
            return new GuardContext(new SforgeConfig().ProtectedBranches, null);
        }

        var config = SforgeConfig.Locate(location);
        return new GuardContext(config.ProtectedBranches, new GitRunner(cwd).CurrentBranch());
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

    /// <summary>Writes the agent state of the workshop that contains <paramref name="cwd"/>; does nothing elsewhere.</summary>
    public static void SetState(string? cwd, AgentState state, DateTimeOffset now)
    {
        try
        {
            var workshop = FindWorkshop(cwd);
            if (workshop is not null)
            {
                StateFile.Write(workshop.StatePath, state, now);
            }
        }
        catch (Exception)
        {
            // A state update is best effort and must not disturb the session.
        }
    }

    /// <summary>
    /// The <c>state</c> hook: writes the state of the hook's session (<c>session_id</c>) in the workshop that contains
    /// its <c>cwd</c>; idle counts a finished turn. Does nothing outside a workshop (session-state).
    /// </summary>
    public static void RecordState(string inputJson, AgentState state, Func<string, string?> env, DateTimeOffset now) =>
        throw new NotImplementedException();

    /// <summary>The SessionStart hook's part of session-state: the session's file exists (idle) from its start.</summary>
    public static void RecordSessionStart(string inputJson, Func<string, string?> env, DateTimeOffset now) =>
        throw new NotImplementedException();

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
