namespace Sforge.Core.Meeting;

/// <summary>
/// The environment of a role process: without the variables that the Claude Code session running sforge sets for
/// its own tools, so a role starts as it would from a plain terminal (role-host-env).
/// </summary>
public static class RoleProcessEnvironment
{
    /// <summary>
    /// Removes the host variables from <paramref name="environment"/> when it comes from inside Claude Code
    /// (a non-empty <c>CLAUDECODE</c>). A candidate is a name that starts with <c>CLAUDE</c> or is <c>AI_AGENT</c>.
    /// With <paramref name="persistentNames"/> (Windows: the registry's User and Machine variables) a candidate is
    /// kept only when that set names it; with null the fixed list of host variables is removed.
    /// </summary>
    public static void RemoveHostVariables(IDictionary<string, string?> environment, IReadOnlySet<string>? persistentNames)
    {
        // The dictionary may compare ordinally, so look CLAUDECODE up by any casing.
        if (!environment.Any(p => p.Key.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.Value)))
        {
            return;
        }

        // The given set's comparer may be ordinal; names compare case-insensitively.
        var persistent = persistentNames is null ? null : new HashSet<string>(persistentNames, StringComparer.OrdinalIgnoreCase);
        var remove = environment.Keys
            .Where(IsCandidate)
            .Where(name => persistent is null ? IsFixedHostName(name) : !persistent.Contains(name))
            .ToList();
        foreach (var name in remove)
        {
            environment.Remove(name);
        }
    }

    private static readonly string[] FixedNames =
    [
        "CLAUDECODE", "CLAUDE_PID", "CLAUDE_EFFORT", "CLAUDE_JOB_DIR", "AI_AGENT", "CLAUDE_AGENT_SDK_VERSION",
        "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_TERMINAL_MCP_TOOLS", "CLAUDE_CODE_ACCOUNT_UUID",
        "CLAUDE_CODE_ORGANIZATION_UUID", "CLAUDE_CODE_USER_EMAIL",
    ];

    private static readonly string[] FixedPrefixes =
    [
        "CLAUDE_CODE_HOST_", "CLAUDE_CODE_SESSION_", "CLAUDE_CODE_CHILD_", "CLAUDE_CODE_MESSAGING_",
        "CLAUDE_CODE_SDK_", "CLAUDE_CODE_DESKTOP_",
    ];

    private static bool IsCandidate(string name) =>
        name.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || name.Equals("AI_AGENT", StringComparison.OrdinalIgnoreCase);

    private static bool IsFixedHostName(string name) =>
        FixedNames.Contains(name, StringComparer.OrdinalIgnoreCase)
        || FixedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
