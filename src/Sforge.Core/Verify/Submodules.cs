namespace Sforge.Core.Verify;

/// <summary>
/// One submodule whose pointer the task changed: where it points, the branch that commit must be on before the
/// root PR may open, and the problem that blocks it (null when none).
/// </summary>
/// <param name="TargetSource"><c>.sforge.json</c>, <c>remote default</c>, or <c>fallback</c>.</param>
public sealed record SubmoduleState(
    string Path,
    string Commit,
    string? Url,
    string Platform,
    string? Target,
    string? TargetSource,
    bool OnTarget,
    string? Problem);

/// <summary>The submodule side of <c>sforge check pr</c>, and <c>sforge pr submodules</c>.</summary>
public static class Submodules
{
    /// <summary>
    /// The direct submodules whose pointer differs between the merge base with <paramref name="baseRef"/> and HEAD.
    /// </summary>
    public static IReadOnlyList<SubmoduleState> Changed(string worktree, string baseRef, string rootPlatform, Func<string?> glabStatus) =>
        throw new NotImplementedException();

    /// <summary>The problems of the changed submodules of a workshop, for <c>sforge check pr</c>.</summary>
    public static IEnumerable<string> Problems(Tasks.Workshop workshop, string? baseRef) =>
        throw new NotImplementedException();

    /// <summary><c>sforge pr submodules</c>.</summary>
    public static Outcome Run(string directory) => throw new NotImplementedException();
}
