using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;

namespace Sforge.Core.Release;

/// <summary>The outcome data of <c>release plan</c>.</summary>
public sealed record ReleaseRecommendation(string? LastTag, string Recommended, string Reason, IReadOnlyList<ReleaseEntry> Entries, string Changelog);

/// <summary>One change merged since the last release.</summary>
public sealed record ReleaseEntry(string Type, string Title, bool Breaking, string Commit);

/// <summary>A merged pull request: its number and its title as the platform shows it.</summary>
public sealed record MergedPullRequest(int Number, string Title);

/// <summary>
/// The merged pull requests of the repository at <paramref name="repositoryRoot"/>, keyed by the full merge commit sha,
/// or null when the platform cannot be asked (offline, not signed in, not GitHub).
/// </summary>
public delegate IReadOnlyDictionary<string, MergedPullRequest>? PullRequestLookup(string repositoryRoot);

/// <summary>
/// <c>sforge release plan</c> (W-12, W-12a): recommends the next version from what was merged into the base
/// branch since the newest release tag, and drafts the CHANGELOG section. It changes nothing.
/// </summary>
public static partial class ReleasePlan
{
    [GeneratedRegex(@"^v(\d+)\.(\d+)\.(\d+)$")]
    private static partial Regex FinalTag();

    [GeneratedRegex(@"(?:^|[/'\s])(feat|fix|refactor|perf|docs|hotfix|chore)(!?)(?:/|\(|:)")]
    private static partial Regex TypeMarker();

    [GeneratedRegex(@"^(feat|fix|refactor|perf|docs|hotfix|chore)(\([^)]*\))?(!?):\s*(.+)$")]
    private static partial Regex ConventionalSubject();

    private static readonly (string Heading, string[] Types)[] Groups =
    [
        ("Features", ["feat"]),
        ("Fixes", ["fix", "hotfix"]),
        ("Performance", ["perf"]),
        ("Other changes", ["refactor", "docs", "chore"]),
    ];

    public static Outcome Run(string directory, string? preRelease, DateOnly today, PullRequestLookup? pullRequests = null)
    {
        if (preRelease is not null && preRelease is not ("alpha" or "beta" or "rc"))
        {
            return Outcome.Error("--pre takes alpha, beta, or rc.");
        }

        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var config = SforgeConfig.Locate(location.MainRoot);
        var git = new GitRunner(location.MainRoot);
        var develop = git.RemoteBranchExists(config.Remote, config.BaseBranch) ? $"{config.Remote}/{config.BaseBranch}" : config.BaseBranch;
        var tags = git.Run("tag", "--merged", develop, "--list", "v*", "--sort=-v:refname").Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToList();
        var lastTag = tags.FirstOrDefault(t => FinalTag().IsMatch(t));
        var range = lastTag is null ? develop : $"{lastTag}..{develop}";

        var entries = Entries(git, range);
        var (major, minor, patch) = lastTag is null ? (0, 0, 0) : Parse(lastTag);
        var next = lastTag is null
            ? "0.1.0"
            : entries.Any(e => e.Breaking) ? $"{major + 1}.0.0"
            : entries.Any(e => e.Type == "feat") ? $"{major}.{minor + 1}.0"
            : $"{major}.{minor}.{patch + 1}";

        var version = next;
        if (preRelease is not null)
        {
            version = $"{next}-{preRelease}{NextPreReleaseNumber(tags, next, preRelease)}";
        }

        var changelog = Changelog(version, today, entries);
        var reason = lastTag is null ? "no release tag yet"
            : entries.Any(e => e.Breaking) ? "a breaking change"
            : entries.Any(e => e.Type == "feat") ? "new features"
            : "fixes and other changes only";
        return Outcome.Ok(
            $"Last release: {lastTag ?? "none"}. Recommended: v{version} ({reason}; {entries.Count} change(s) since). The developer decides the version.\n\n{changelog}",
            new ReleaseRecommendation(lastTag, version, reason, entries, changelog));
    }

    /// <summary>
    /// The next number of a pre-release of <paramref name="version"/>: tags have the ss-build form <c>v1.2.0-beta4</c>;
    /// the earlier form <c>v1.2.0-beta.4</c> also counts, so the sequence continues.
    /// </summary>
    public static int NextPreReleaseNumber(IEnumerable<string> tags, string version, string kind)
    {
        var pattern = new Regex($@"^v{Regex.Escape(version)}-{kind}\.?(\d+)$");
        return tags.Select(t => pattern.Match(t.Trim()))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0).Max() + 1;
    }

    private static (int, int, int) Parse(string tag)
    {
        var m = FinalTag().Match(tag);
        return (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The changes on the first-parent line of the base branch: merge commits name the task branch
    /// (<c>feat/x</c>) and carry the PR title; direct commits use conventional subjects.
    /// </summary>
    internal static List<ReleaseEntry> Entries(GitRunner git, string range)
    {
        var log = git.TryRun("log", "--first-parent", "--format=%h%x1f%P%x1f%s%x1f%b%x1e", range);
        var entries = new List<ReleaseEntry>();
        if (!log.Success)
        {
            return entries;
        }

        foreach (var record in log.StdOut.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Trim('\n', '\r').Split('\x1f');
            if (parts.Length < 4)
            {
                continue;
            }

            var (sha, parents, subject, body) = (parts[0], parts[1], parts[2], parts[3]);
            var breaking = body.Contains("BREAKING CHANGE", StringComparison.Ordinal);
            var isMerge = parents.Trim().Contains(' ');
            if (isMerge)
            {
                var marker = TypeMarker().Match(subject);
                if (!marker.Success)
                {
                    continue;
                }

                // GitHub and GitLab put the PR title in the first body line; a local merge has only the subject.
                var firstBodyLine = body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.Contains(':', StringComparison.Ordinal))
                    ?? body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                var conventional = firstBodyLine is null ? null : ConventionalSubject().Match(firstBodyLine);
                var title = conventional is { Success: true } ? conventional.Groups[4].Value : firstBodyLine ?? subject;
                entries.Add(new ReleaseEntry(marker.Groups[1].Value, title, breaking || marker.Groups[2].Value == "!"
                    || conventional is { Success: true } && conventional.Groups[3].Value == "!", sha));
            }
            else
            {
                var conventional = ConventionalSubject().Match(subject);
                if (conventional.Success)
                {
                    entries.Add(new ReleaseEntry(conventional.Groups[1].Value, conventional.Groups[4].Value,
                        breaking || conventional.Groups[3].Value == "!", sha));
                }
            }
        }

        entries.Reverse();
        return entries;
    }

    /// <summary>The CHANGELOG section, derived from the merged changes (derive instead of sync).</summary>
    internal static string Changelog(string version, DateOnly date, IReadOnlyList<ReleaseEntry> entries)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"## v{version} ({date:yyyy-MM-dd})\n");
        var breaking = entries.Where(e => e.Breaking).ToList();
        if (breaking.Count > 0)
        {
            sb.Append("\n### Breaking changes\n\n");
            foreach (var e in breaking)
            {
                sb.Append(CultureInfo.InvariantCulture, $"- {e.Title}\n");
            }
        }

        foreach (var (heading, types) in Groups)
        {
            var group = entries.Where(e => types.Contains(e.Type)).ToList();
            if (group.Count == 0)
            {
                continue;
            }

            sb.Append(CultureInfo.InvariantCulture, $"\n### {heading}\n\n");
            foreach (var e in group)
            {
                sb.Append(CultureInfo.InvariantCulture, $"- {e.Title}\n");
            }
        }

        return sb.ToString();
    }
}
