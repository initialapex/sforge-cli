using Sforge.Core.Config;

namespace Sforge.Core.Versioning;

/// <summary>The state of one copied generator script compared with the bundled script of the same name.</summary>
/// <param name="Name">The file name, such as <c>Update-GitVersion.ps1</c>.</param>
/// <param name="State">current, older, newer, modified, or missing.</param>
/// <param name="Path">The tracked copy, relative to the repository root; null when missing.</param>
public sealed record ScriptState(string Name, string State, string? CopyVersion, string? BundledVersion, string? Path);

/// <summary>Where a repository's version comes from and what builds it.</summary>
/// <param name="Toolchains">msbuild, esp-idf, firmware: the toolchains whose files are tracked.</param>
/// <param name="Source">git-version (the generator scripts are tracked), files (versionFiles), or none.</param>
/// <param name="Propose">git-version when a toolchain is found and the version has no source; otherwise null.</param>
public sealed record VersionReport(IReadOnlyList<string> Toolchains, string Source, IReadOnlyList<ScriptState> Scripts, string? Propose);

/// <summary>
/// Inspects how a repository is versioned (git-version decisions, 2026-12-06): the toolchains it builds with, the
/// source of its version, and the copied generator scripts against the ones the plugin ships.
/// </summary>
public static class VersionCheck
{
    /// <summary>Inspects the files tracked in the worktree at <paramref name="worktree"/>.</summary>
    public static VersionReport Inspect(string worktree, SforgeConfig config, string? bundledScripts) =>
        throw new NotImplementedException();

    /// <summary><c>sforge version check</c>.</summary>
    public static Outcome Run(string directory, string? scriptsFolder) => throw new NotImplementedException();

    /// <summary>The scripts the plugin ships: <c>&lt;plugin&gt;/skills/release/scripts</c>, next to <c>&lt;plugin&gt;/tools/sforge.exe</c>.</summary>
    public static string? DefaultScriptsFolder() => throw new NotImplementedException();
}
