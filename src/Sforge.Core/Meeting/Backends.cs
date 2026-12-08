namespace Sforge.Core.Meeting;

/// <summary>An external process to run: the claude executable with its arguments.</summary>
public sealed record ProcessSpec(
    string File,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string WorkingDirectory);

/// <summary>Exit code and standard output lines; <paramref name="TimedOut"/> when the process was killed.</summary>
public sealed record ProcessResult(int ExitCode, IReadOnlyList<string> Output, bool TimedOut = false);

public interface IProcessRunner
{
    ProcessResult Run(ProcessSpec spec, TimeSpan timeout);
}

/// <summary>Disallowed tools of a read-only role (role-access).</summary>
public static class RoleTools
{
    public const string ReadOnlyDisallowed = "Edit,Write,MultiEdit,NotebookEdit";
}

/// <summary>
/// Terminal mode: each role is a <c>claude --bg</c> session named <c>&lt;workshop&gt;-&lt;role&gt;</c> that the
/// developer can attach to (background-roles).
/// </summary>
public sealed class BackgroundBackend(IProcessRunner runner, Func<DateTimeOffset> clock, Action<TimeSpan> sleep, string? pluginDir)
    : IRoleBackend
{
    private IProcessRunner Runner { get; } = runner;

    private Func<DateTimeOffset> Clock { get; } = clock;

    private Action<TimeSpan> Sleep { get; } = sleep;

    private string? PluginDir { get; } = pluginDir;

    public TurnResult RunTurn(RoleTurn turn) => throw new NotImplementedException();
}

/// <summary>
/// The app and the tests: each turn is one <c>claude -p</c> process that resumes the role's session (headless-roles).
/// </summary>
public sealed class HeadlessBackend(IProcessRunner runner, string sforgePath, string? pluginDir) : IRoleBackend
{
    private IProcessRunner Runner { get; } = runner;

    private string SforgePath { get; } = sforgePath;

    private string? PluginDir { get; } = pluginDir;

    public TurnResult RunTurn(RoleTurn turn) => throw new NotImplementedException();
}
