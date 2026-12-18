using System.Text.RegularExpressions;
using Sforge.Core.Git;

namespace Sforge.Core.Locking;

/// <summary>A locked item that differs from its baseline.</summary>
public sealed record LockViolation(string Key, LockKind Kind, string? CaseId, string Change);

/// <summary>
/// A commit with the <c>Sforge-Target</c> trailer, its case ids, the unlocks agreed after it, and the first-parent
/// commits after it (oldest first) with the merged side of each merge commit.
/// </summary>
public sealed record LockBaseline(
    string TargetSha,
    string TaskId,
    IReadOnlyList<string> CaseIds,
    IReadOnlyList<(string Sha, string Name, string Reason)> Unlocks,
    IReadOnlyList<(string Sha, string FirstParent, string? MergedSide)> Commits);

/// <summary>
/// Test locking (P-04, T3-f). The baseline is the commit with the <c>Sforge-Target</c> trailer on the
/// branch's own first-parent line, found in git so CI needs no other file. A later commit on that line with
/// <c>Sforge-Unlock: &lt;name&gt;; &lt;reason&gt;</c> moves the baseline of that one item to that commit, after the
/// developer agreed. A merge of the base moves the baseline of the items that the base changed and the merge took
/// unchanged; commits that a merge brings in (another task's target or unlocks) never count.
/// </summary>
public static partial class LockService
{
    public const string TargetTrailer = "Sforge-Target";
    public const string CaseTrailer = "Sforge-Case";
    public const string UnlockTrailer = "Sforge-Unlock";

    [GeneratedRegex(@"^Sforge-Case:\s*(\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex CaseLine();

    [GeneratedRegex(@"^Sforge-Target:\s*(\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex TargetLine();

    [GeneratedRegex(@"^Sforge-Unlock:\s*([^;\n]+?)\s*;\s*(.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex UnlockLine();

    /// <summary>
    /// Finds the newest target commit on the first-parent line of <c>base..HEAD</c> and the unlocks after it; null when
    /// there is none. Only the task branch's own line counts: commits a merge brings in (another task's target or
    /// unlocks) do not.
    /// </summary>
    public static LockBaseline? FindBaseline(GitRunner git, string baseRef)
    {
        var range = git.TryRun("merge-base", baseRef, "HEAD") is { Success: true } mb ? $"{mb.Output}..HEAD" : "HEAD";
        var log = git.TryRun("log", "--first-parent", "--format=%H%x1f%P%x1f%B%x1e", range);
        if (!log.Success)
        {
            return null;
        }

        // Newest first: collect unlocks and commits until the newest target commit.
        var unlocks = new List<(string, string, string)>();
        var commits = new List<(string, string, string?)>();
        foreach (var record in log.StdOut.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Trim('\n', '\r').Split('\x1f', 3);
            if (parts.Length < 3)
            {
                continue;
            }

            var (sha, parents, body) = (parts[0].Trim(), parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), parts[2]);
            foreach (Match unlock in UnlockLine().Matches(body))
            {
                unlocks.Add((sha, unlock.Groups[1].Value.Trim(), unlock.Groups[2].Value.Trim()));
            }

            var target = TargetLine().Match(body);
            if (target.Success)
            {
                unlocks.Reverse();
                commits.Reverse();
                var cases = CaseLine().Matches(body).Select(m => m.Groups[1].Value).ToList();
                return new LockBaseline(sha, target.Groups[1].Value, cases, unlocks, commits);
            }

            commits.Add((sha, parents.FirstOrDefault() ?? string.Empty, parents.Length > 1 ? parents[1] : null));
        }

        return null;
    }

    /// <summary>Unlock trailers in a commit message that is being written (commit-msg hook).</summary>
    public static IReadOnlyList<string> UnlocksInMessage(string message) =>
        UnlockLine().Matches(message.Replace("\r\n", "\n")).Select(m => m.Groups[1].Value.Trim()).ToList();

    /// <summary>Unlock trailers with their reasons, for the lessons store.</summary>
    public static IReadOnlyList<(string Item, string Reason)> UnlocksWithReasons(string message) =>
        UnlockLine().Matches(message.Replace("\r\n", "\n"))
            .Select(m => (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim()))
            .ToList();

    /// <summary>
    /// The locked items at the baseline: the target commit, then each later first-parent commit in order, a merge
    /// re-baselining what it took from the merged side (<see cref="RebaselineMerge"/>) before the commit's agreed unlocks.
    /// </summary>
    public static Dictionary<string, LockedItem> BaselineItems(GitRunner git, LockBaseline baseline, IReadOnlyList<string>? testPaths)
    {
        var caseIds = baseline.CaseIds;
        var items = Snapshot(git, new FileSource.Commit(baseline.TargetSha), caseIds, testPaths).ToDictionary(i => i.Key, StringComparer.Ordinal);
        foreach (var (sha, firstParent, mergedSide) in baseline.Commits)
        {
            var names = baseline.Unlocks.Where(u => u.Sha == sha).Select(u => u.Name).ToList();
            if (mergedSide is null && names.Count == 0)
            {
                continue;
            }

            var later = Snapshot(git, new FileSource.Commit(sha), caseIds, testPaths);
            if (mergedSide is not null)
            {
                RebaselineMerge(git, items, later, firstParent, mergedSide, testPaths);
            }

            var laterByKey = later.ToDictionary(i => i.Key, StringComparer.Ordinal);
            foreach (var name in names)
            {
                foreach (var key in items.Keys.Where(k => Matches(items[k], name)).ToList())
                {
                    if (laterByKey.TryGetValue(key, out var updated))
                    {
                        items[key] = updated;
                    }
                    else
                    {
                        items.Remove(key);
                    }
                }
            }
        }

        return items;
    }

    /// <summary>
    /// Applies a merge that is not committed yet (<c>MERGE_HEAD</c>: the commit-msg hook of a merge, or an unfinished
    /// <c>git merge --no-commit</c>) to <paramref name="items"/>, with HEAD as the first parent and
    /// <paramref name="current"/> (the staged or working state) as the merge result.
    /// </summary>
    public static void RebaselinePendingMerge(GitRunner git, Dictionary<string, LockedItem> items, IReadOnlyCollection<LockedItem> current,
        IReadOnlyList<string>? testPaths)
    {
        if (git.TryRun("rev-parse", "-q", "--verify", "MERGE_HEAD") is { Success: true } mergeHead)
        {
            RebaselineMerge(git, items, current, "HEAD", mergeHead.Output, testPaths);
        }
    }

    /// <summary>
    /// What a merge takes from a change of the merged side was reviewed there and is not this task's edit: an item that
    /// the merged side changed since the merge base of the two sides, whose value in <paramref name="result"/> equals the
    /// merged side and differs from the first parent, takes the result as its baseline (dropped when the merged side
    /// removed it). An item absent on both the merge base and the merged side was not changed by the merged side, so a
    /// merge that drops this task's own locked test stays a violation; so does a value that differs from the merged side.
    /// All three commits are read by the item's key (<see cref="TestLocator.HashesByKey"/>), not through their tagged
    /// tests, so a shared helper that no tagged test on the merged side uses still has its value there. Without a merge
    /// base, the merge base counts as empty.
    /// </summary>
    private static void RebaselineMerge(GitRunner git, Dictionary<string, LockedItem> items, IReadOnlyCollection<LockedItem> result,
        string firstParent, string mergedSide, IReadOnlyList<string>? testPaths)
    {
        var now = result.ToDictionary(i => i.Key, StringComparer.Ordinal);
        var first = TestLocator.HashesByKey(TestFiles(git, new FileSource.Commit(firstParent), testPaths), items.Keys);
        var merged = TestLocator.HashesByKey(TestFiles(git, new FileSource.Commit(mergedSide), testPaths), items.Keys);
        var mergeBase = git.TryRun("merge-base", firstParent, mergedSide) is { Success: true } mb
            ? TestLocator.HashesByKey(TestFiles(git, new FileSource.Commit(mb.Output), testPaths), items.Keys)
            : [];
        foreach (var key in items.Keys.ToList())
        {
            var value = now.GetValueOrDefault(key)?.Hash;
            var mergedValue = merged.GetValueOrDefault(key);
            if (mergedValue == mergeBase.GetValueOrDefault(key) || value != mergedValue || value == first.GetValueOrDefault(key))
            {
                continue;
            }

            if (now.TryGetValue(key, out var updated))
            {
                items[key] = updated;
            }
            else
            {
                items.Remove(key);
            }
        }
    }

    /// <summary>Locked items computed from the test files of a source (<see cref="TestFiles"/>).</summary>
    public static List<LockedItem> Snapshot(GitRunner git, FileSource source, IReadOnlyCollection<string> caseIds,
        IReadOnlyList<string>? testPaths, IReadOnlyDictionary<string, string?>? overrides = null) =>
        TestLocator.Locate(TestFiles(git, source, testPaths, overrides), caseIds);

    /// <summary>
    /// The test code of a source with its contents. The scope is judged from the same source, so a commit's own
    /// project files decide which of its files are test code. <paramref name="overrides"/> replaces contents
    /// (an edit that is not on disk yet).
    /// </summary>
    public static Dictionary<string, string?> TestFiles(GitRunner git, FileSource source, IReadOnlyList<string>? testPaths,
        IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var reader = new GitFileReader(git);
        var all = reader.ListFiles(source);
        var scope = TestScope.FromFiles(all, reader.Read(source, all.Where(TestScope.IsMsBuildFile)), testPaths);
        var files = new Dictionary<string, string?>(reader.Read(source, all.Where(scope.IsTest)), StringComparer.Ordinal);
        foreach (var (path, content) in overrides ?? new Dictionary<string, string?>())
        {
            if (scope.IsTest(path))
            {
                files[path] = content;
            }
        }

        return files;
    }

    /// <summary>Compares the current items with the baseline; items named in <paramref name="allowed"/> are skipped.</summary>
    public static List<LockViolation> Compare(
        IReadOnlyDictionary<string, LockedItem> baseline, IEnumerable<LockedItem> current, IReadOnlyCollection<string> allowed)
    {
        var now = current.ToDictionary(i => i.Key, StringComparer.Ordinal);
        var violations = new List<LockViolation>();
        foreach (var (key, item) in baseline)
        {
            if (allowed.Any(a => Matches(item, a)))
            {
                continue;
            }

            if (!now.TryGetValue(key, out var currentItem))
            {
                violations.Add(new LockViolation(key, item.Kind, item.CaseId, "removed"));
            }
            else if (currentItem.Hash != item.Hash)
            {
                violations.Add(new LockViolation(key, item.Kind, item.CaseId, "changed"));
            }
        }

        return violations;
    }

    /// <summary>An unlock name matches an item by its key, its <c>Type.Member</c> name, or its file path.</summary>
    public static bool Matches(LockedItem item, string name) =>
        string.Equals(item.Key, name, StringComparison.Ordinal)
        || string.Equals(item.Name, name, StringComparison.Ordinal)
        || item.Name.EndsWith("." + name, StringComparison.Ordinal);

    public static string Describe(IReadOnlyList<LockViolation> violations, LockBaseline baseline) =>
        $"Locked tests changed since the target commit {baseline.TargetSha[..7]} ({baseline.TaskId}):\n- "
        + string.Join("\n- ", violations.Select(v => $"{v.Key} [{v.Kind}{(v.CaseId is null ? string.Empty : $", case {v.CaseId}")}]: {v.Change}"))
        + "\nA locked test changes only with the developer's agreement. If they agree, commit the change with the trailer "
        + $"'{UnlockTrailer}: <Type.Member or file>; <reason>' and record the reason in Decisions.";
}
