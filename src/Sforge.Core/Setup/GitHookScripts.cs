namespace Sforge.Core.Setup;

/// <summary>
/// Git hook scripts that setup writes into the repository's <c>.githooks</c> folder (T7-4).
/// The scripts are committed and shared by the team; each machine stores the path of its
/// sforge executable in the local git config key <c>sforge.exe</c>.
/// </summary>
public static class GitHookScripts
{
    public const string FolderName = ".githooks";

    /// <summary>Hook names that sforge installs.</summary>
    public static IReadOnlyList<string> Names { get; } = ["commit-msg"];

    /// <summary>Marker line that identifies a script written by sforge.</summary>
    public const string Marker = "# sforge-managed-hook";

    public static string For(string hookName) =>
        $$"""
        #!/bin/sh
        {{Marker}}
        # sforge: {{hookName}} hook, written by sforge setup. Change .sforge.json, not this file.

        # Run a hook that lived in .git/hooks before sforge took over core.hooksPath.
        legacy="$(git rev-parse --git-common-dir)/hooks/{{hookName}}"
        if [ -x "$legacy" ]; then
          "$legacy" "$@" || exit $?
        fi

        exe="$(git config --get sforge.exe)"
        if [ -z "$exe" ] || [ ! -f "$exe" ]; then
          echo "sforge: no sforge executable is configured on this machine; run /sforge:setup. Skipping the sforge {{hookName}} check." >&2
          exit 0
        fi

        exec "$exe" hook git {{hookName}} "$@"

        """.Replace("\r\n", "\n");
}
