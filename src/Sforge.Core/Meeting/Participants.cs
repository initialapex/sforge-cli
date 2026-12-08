namespace Sforge.Core.Meeting;

/// <summary>Who takes part in a thread, and who is calling the CLI (role-identity).</summary>
public static class Participants
{
    public const string Lead = "lead";
    public const string Developer = "developer";

    /// <summary>Set by meet run for every role session: the role's name.</summary>
    public const string RoleVariable = "SFORGE_ROLE";

    /// <summary>Set by meet run for every role session: the thread the role was woken for.</summary>
    public const string ThreadVariable = "SFORGE_THREAD";

    /// <summary>Set by Claude Code for its tools and hooks.</summary>
    public const string ClaudeCodeVariable = "CLAUDECODE";

    /// <summary>
    /// The caller: the role named by <c>SFORGE_ROLE</c>; else the lead inside Claude Code (<c>CLAUDECODE=1</c>);
    /// else the developer in their own shell.
    /// </summary>
    public static string Caller(Func<string, string?> env) => throw new NotImplementedException();
}
