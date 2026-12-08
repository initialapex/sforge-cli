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
    public static void RemoveHostVariables(IDictionary<string, string?> environment, IReadOnlySet<string>? persistentNames) =>
        throw new NotImplementedException();
}
