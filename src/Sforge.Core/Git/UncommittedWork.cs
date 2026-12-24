using System.ComponentModel;
using Sforge.Core.Repo;

namespace Sforge.Core.Git;

/// <summary>
/// One file that is in no commit. <c>Path</c> is relative to the worktree, with <c>/</c>; <c>Status</c> is modified,
/// added, deleted, conflicted, or untracked.
/// </summary>
public sealed record UncommittedFile(string Path, string Status);

/// <summary>
/// What deleting a worktree would lose: <c>Files</c>, without ignored files, or null with the <c>Error</c> why the
/// state cannot be read. An unreadable state never counts as clean.
/// </summary>
public sealed record UncommittedWork(IReadOnlyList<UncommittedFile>? Files, string? Error)
{
    private const int MaxListed = 20;

    public static UncommittedWork Read(string worktree)
    {
        var git = new GitRunner(worktree);
        try
        {
            // Without its .git file a worktree reads as a part of the main checkout, which ignores it: clean, exit 0.
            var top = git.TryRun("rev-parse", "--show-toplevel");
            if (!top.Success)
            {
                return Unreadable(top, "git rev-parse");
            }

            if (!RepoLocation.PathsEqual(top.Output, worktree))
            {
                return new(null, $"{worktree} is not a git worktree of its own; git reads it as a part of {top.Output}.");
            }

            // Every option is explicit, so no git config can hide a file. A tracked file that someone marked
            // skip-worktree or assume-unchanged in this worktree stays hidden: they told git to ignore its changes.
            var status = git.TryRun("status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames", "--ignore-submodules=none");

            // git only warns about a folder that it cannot list, and still exits with 0.
            return !status.Success || status.StdErr.Trim().Length > 0
                ? Unreadable(status, "git status")
                : new([.. status.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Select(entry => new UncommittedFile(entry[3..], StatusOf(entry[..2])))], null);
        }
        catch (Win32Exception exception)
        {
            // The folder is missing or cannot be entered.
            return new(null, exception.Message);
        }
    }

    /// <summary>The files for a message, one per line; a long list is cut.</summary>
    public static string Describe(IReadOnlyList<UncommittedFile> files)
    {
        var lines = files.Take(MaxListed).Select(f => $"  {f.Path} ({f.Status})");
        return string.Join("\n", files.Count > MaxListed ? lines.Append($"  and {files.Count - MaxListed} more") : lines);
    }

    private static UncommittedWork Unreadable(GitResult result, string command)
    {
        var reason = result.StdErr.Trim();
        return new(null, reason.Length > 0 ? reason : $"{command} failed with exit code {result.ExitCode}.");
    }

    /// <summary>
    /// Names git's two letters, the index against HEAD and the worktree against the index. A file that HEAD does not
    /// have is added, also when it is gone from the worktree (AD): its content is then only in the index.
    /// </summary>
    private static string StatusOf(string letters) => letters switch
    {
        "??" => "untracked",
        "DD" or "AA" or "AU" or "UA" or "DU" or "UD" or "UU" => "conflicted",
        ['A', _] or " A" => "added",
        [_, 'D'] or "D " => "deleted",
        _ => "modified",
    };
}
