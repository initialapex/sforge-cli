using Sforge.Core.Git;

namespace Sforge.Core.Setup;

/// <summary>
/// Git hook scripts that setup writes into <c>&lt;git dir&gt;/sforge-hooks</c> (T7-4). The folder lives inside
/// the git folder, so every worktree shares it and no checkout or branch switch can remove it. Each machine
/// runs setup once; the scripts call the executable stored in the local git config key <c>sforge.exe</c>.
/// </summary>
public static class GitHookScripts
{
    public const string FolderName = "sforge-hooks";

    /// <summary>Hook names that sforge installs.</summary>
    public static IReadOnlyList<string> Names { get; } = ["commit-msg"];

    /// <summary>Marker line that identifies a script written by sforge.</summary>
    public const string Marker = "# sforge-managed-hook";

    /// <summary>The hooks folder of the repository: <c>&lt;common git dir&gt;/sforge-hooks</c>.</summary>
    public static string FolderFor(GitRunner git) =>
        Path.Combine(git.Run("rev-parse", "--path-format=absolute", "--git-common-dir").Output, FolderName);

    public static string For(string hookName) =>
        $$"""
        #!/bin/sh
        {{Marker}}
        # sforge: {{hookName}} hook, written by sforge setup on this machine.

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
