using System.Text;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;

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

/// <summary>
/// The submodule side of <c>sforge check pr</c>, and <c>sforge pr submodules</c>: a root PR opens only when
/// every submodule pointer the task changed is on that submodule's target branch. One level; nested submodules
/// are not checked.
/// </summary>
public static class Submodules
{
    private const string GitlinkMode = "160000";
    private static readonly TimeSpan DefaultFetchTimeout = TimeSpan.FromSeconds(60);
    private static readonly string[] FallbackBranches = ["main", "master"];

    /// <summary>
    /// The direct submodules whose pointer differs between the merge base with <paramref name="baseRef"/> and HEAD.
    /// <paramref name="glabStatus"/> answers <c>glab auth status</c> for a host that is neither github.com nor
    /// named gitlab; it is only asked when the root is on GitHub or GitLab. Each fetch gives up after
    /// <paramref name="fetchTimeout"/> (60 seconds by default) and what is already fetched decides, as offline.
    /// </summary>
    public static IReadOnlyList<SubmoduleState> Changed(string worktree, string baseRef, string rootPlatform, Func<string?> glabStatus,
        TimeSpan? fetchTimeout = null)
    {
        var git = new GitRunner(worktree);
        var head = Gitlinks(git, "HEAD");
        if (head.Count == 0)
        {
            return [];
        }

        var mergeBase = git.TryRun("merge-base", baseRef, "HEAD");
        var before = mergeBase.Success ? Gitlinks(git, mergeBase.Output) : new Dictionary<string, string>();
        var hosted = rootPlatform is "github" or "gitlab";
        var timeout = fetchTimeout ?? DefaultFetchTimeout;
        return head
            .Where(link => !before.TryGetValue(link.Key, out var old) || old != link.Value)
            .Select(link => Inspect(worktree, link.Key, link.Value, rootPlatform, hosted ? glabStatus : () => null, timeout))
            .ToList();
    }

    /// <summary>The problems of the changed submodules of a workshop, for <c>sforge check pr</c>.</summary>
    public static IEnumerable<string> Problems(Workshop workshop, string? baseRef) =>
        ForWorkshop(workshop, baseRef).Select(s => s.Problem).OfType<string>();

    /// <summary><c>sforge pr submodules</c>.</summary>
    public static Outcome Run(string directory)
    {
        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return Outcome.Error($"{directory} is not inside a workshop.");
        }

        var submodules = ForWorkshop(workshop, ReqFile.Load(workshop.ReqPath).Base);
        if (submodules.Count == 0)
        {
            return Outcome.Ok("This task changed no submodule pointer.", new { submodules });
        }

        var text = new StringBuilder("Changed submodules:");
        foreach (var s in submodules)
        {
            text.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"\n- {s.Path} at {Short(s.Commit)} ({s.Platform}), target {s.Target ?? "?"} ({s.TargetSource ?? "unknown"}): ");
            text.Append(s.Problem ?? "on the target branch");
        }

        return Outcome.Ok(text.ToString(), new { submodules });
    }

    private static IReadOnlyList<SubmoduleState> ForWorkshop(Workshop workshop, string? baseRef)
    {
        var location = Repo.RepoLocation.Find(workshop.WorktreePath);
        var config = location is null ? new SforgeConfig() : SforgeConfig.Locate(location);
        return Changed(workshop.WorktreePath, baseRef ?? config.BaseBranch, config.Platform,
            () => PlatformDetector.RunGlabStatus(Environment.ProcessPath));
    }

    /// <summary>Submodule path to commit, from the gitlink entries of a tree.</summary>
    private static Dictionary<string, string> Gitlinks(GitRunner git, string treeish)
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var listed = git.TryRun("ls-tree", "-r", "-z", "--full-tree", treeish);
        if (!listed.Success)
        {
            return links;
        }

        // Each entry: "<mode> <type> <object>\t<path>", separated by NUL.
        foreach (var entry in listed.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t', StringComparison.Ordinal);
            var fields = tab < 0 ? [] : entry[..tab].Split(' ');
            if (fields.Length == 3 && fields[0] == GitlinkMode)
            {
                links[entry[(tab + 1)..]] = fields[2];
            }
        }

        return links;
    }

    private static SubmoduleState Inspect(string worktree, string path, string commit, string rootPlatform, Func<string?> glabStatus,
        TimeSpan fetchTimeout)
    {
        var folder = Path.Combine(worktree, path.Replace('/', Path.DirectorySeparatorChar));
        if (!IsCheckedOut(folder))
        {
            return new SubmoduleState(path, commit, null, "unknown", null, null, false,
                $"Submodule {path} is not checked out in this worktree: run git submodule update --init {path}, then check again.");
        }

        var git = new GitRunner(folder);
        if (!HasCommit(git, commit))
        {
            // Another checkout moved the pointer: the commit may be on the remote already. Its .sforge.json decides
            // the target branch, so it has to be here before anything is judged.
            // The remote's name is in that .sforge.json too, so every remote is fetched.
            var fetched = git.TryRun(fetchTimeout, "fetch", "-q", "--all");
            if (!HasCommit(git, commit))
            {
                var origin = git.TryRun("remote", "get-url", "origin") is { Success: true } o ? o.Output : null;
                return new SubmoduleState(path, commit, origin, "unknown", null, null, false, fetched.Success
                    ? $"Submodule {path} points at {Short(commit)}, which neither this checkout of {path} nor its remote has: "
                      + "push that commit from where it was made, then check again."
                    : $"Submodule {path} points at {Short(commit)}, which this checkout of {path} does not have, and fetching "
                      + $"its remote failed ({FirstLine(fetched.StdErr)}): check the connection, then check again.");
            }
        }

        var config = ConfigAt(git, commit);
        var remote = config?.Remote ?? "origin";
        var url = git.TryRun("remote", "get-url", remote) is { Success: true } got ? got.Output : null;
        var platform = config is { Platform: "github" or "gitlab" } ? config.Platform : DetectPlatform(url, glabStatus);

        if (rootPlatform is "github" or "gitlab" && platform is "github" or "gitlab" && platform != rootPlatform)
        {
            return new SubmoduleState(path, commit, url, platform, null, null, false,
                $"Submodule {path} is on {platform} while the root is on {rootPlatform}: mixed GitHub/GitLab is not supported. "
                + "Open its PR or MR and update the pointer by hand.");
        }

        var (target, source) = TargetBranch(git, config, remote);
        if (target is null)
        {
            return new SubmoduleState(path, commit, url, platform, null, null, false,
                $"Submodule {path} has no target branch: set baseBranch in its .sforge.json, or give its remote a default branch.");
        }

        if (url is not null)
        {
            // A merge on the server shows only after a fetch; offline, what is already fetched decides.
            git.TryRun(fetchTimeout, "fetch", "-q", remote, target);
        }

        var reference = git.RemoteBranchExists(remote, target) ? $"{remote}/{target}" : git.BranchExists(target) ? target : null;
        var onTarget = reference is not null && git.IsAncestor(commit, reference);
        return new SubmoduleState(path, commit, url, platform, target, source, onTarget, onTarget
            ? null
            : $"Submodule {path} points at {Short(commit)}, which is not on its target branch {target} yet: "
              + "open its PR or MR, wait until it is merged, then point the root at the merged commit.");
    }

    private static bool HasCommit(GitRunner git, string commit) =>
        git.TryRun("cat-file", "-e", $"{commit}^{{commit}}").Success;

    private static bool IsCheckedOut(string folder) =>
        Directory.Exists(folder) && (Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git")));

    /// <summary>The submodule's <c>.sforge.json</c> at the pointed commit, or null.</summary>
    private static SforgeConfig? ConfigAt(GitRunner git, string commit)
    {
        var shown = git.TryRun("show", $"{commit}:{SforgeConfig.FileName}");
        if (!shown.Success)
        {
            return null;
        }

        try
        {
            return SforgeConfig.Parse(shown.StdOut);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private static (string? Target, string? Source) TargetBranch(GitRunner git, SforgeConfig? config, string remote)
    {
        if (config is not null)
        {
            return (config.BaseBranch, SforgeConfig.FileName);
        }

        var head = git.TryRun("symbolic-ref", "--quiet", $"refs/remotes/{remote}/HEAD");
        var prefix = $"refs/remotes/{remote}/";
        if (head.Success && head.Output.StartsWith(prefix, StringComparison.Ordinal))
        {
            return (head.Output[prefix.Length..], "remote default");
        }

        var fallback = FallbackBranches.FirstOrDefault(b => git.RemoteBranchExists(remote, b))
            ?? FallbackBranches.FirstOrDefault(git.BranchExists);
        return fallback is null ? (null, null) : (fallback, "fallback");
    }

    private static string DetectPlatform(string? url, Func<string?> glabStatus)
    {
        // A local path or file URL has no hosting platform.
        if (url is null || url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(url) || url.StartsWith('.'))
        {
            return "none";
        }

        return PlatformDetector.Detect(url, glabStatus);
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no message";

    private static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;
}
