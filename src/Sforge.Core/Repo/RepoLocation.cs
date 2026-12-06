using Sforge.Core.Git;

namespace Sforge.Core.Repo;

/// <summary>
/// Where a directory sits: the root of the main checkout (the "lobby", T0-4c) and the
/// top of the current worktree, which is the same folder when not inside a task worktree.
/// </summary>
public sealed record RepoLocation(string MainRoot, string WorktreeTop)
{
    public bool IsLinkedWorktree => !PathsEqual(MainRoot, WorktreeTop);

    /// <summary>Finds the repository that contains <paramref name="directory"/>, or null when it is not in one.</summary>
    public static RepoLocation? Find(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        var git = new GitRunner(directory);
        var top = git.TryRun("rev-parse", "--show-toplevel");
        var common = git.TryRun("rev-parse", "--path-format=absolute", "--git-common-dir");
        if (!top.Success || !common.Success)
        {
            return null;
        }

        var worktreeTop = Normalize(top.Output);
        var commonDir = Normalize(common.Output);

        // The common git dir of a normal repository is "<root>/.git"; its parent is the main checkout.
        var mainRoot = string.Equals(Path.GetFileName(commonDir), ".git", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(commonDir)!
            : worktreeTop;
        return new RepoLocation(mainRoot, worktreeTop);
    }

    public static string Normalize(string path) =>
        Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar))
            .TrimEnd(Path.DirectorySeparatorChar);

    public static bool PathsEqual(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
}
