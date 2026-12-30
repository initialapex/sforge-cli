using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;

namespace Sforge.Core.Release;

/// <summary>The outcome data of <c>release plan</c>.</summary>
/// <param name="LeftOut">Merges that give no CHANGELOG line (no type or no title), as "short-sha subject".</param>
public sealed record ReleaseRecommendation(string? LastTag, string Recommended, string Reason, IReadOnlyList<ReleaseEntry> Entries, string Changelog, IReadOnlyList<string> LeftOut);

/// <summary>One change merged since the last release.</summary>
public sealed record ReleaseEntry(string Type, string Title, bool Breaking, string Commit);

/// <summary>A merged pull request: its number and its title as the platform shows it.</summary>
public sealed record MergedPullRequest(int Number, string Title);

/// <summary>
/// The merged pull requests of the repository at <paramref name="repositoryRoot"/>, keyed by the full merge commit sha,
/// or null when the platform cannot be asked (offline, not signed in, not GitHub).
/// </summary>
public delegate IReadOnlyDictionary<string, MergedPullRequest>? PullRequestLookup(string repositoryRoot);

/// <summary>The CHANGELOG lines since the last release, and the merges that give none.</summary>
public sealed record ReleaseChanges(IReadOnlyList<ReleaseEntry> Entries, IReadOnlyList<string> LeftOut);

/// <summary>
/// <c>sforge release plan</c> (W-12, W-12a): recommends the next version from what was merged into the base
/// branch since the newest release tag, and drafts the CHANGELOG section. It changes nothing.
/// </summary>
public static partial class ReleasePlan
{
    [GeneratedRegex(@"^v(\d+)\.(\d+)\.(\d+)$")]
    private static partial Regex FinalTag();

    // The first path segment of a merged branch: the sforge types, and the Git Flow names feature and bugfix.
    [GeneratedRegex(@"^(feat|fix|refactor|perf|docs|hotfix|chore|feature|bugfix)(!?)$")]
    private static partial Regex BranchType();

    [GeneratedRegex(@"^Merge pull request #(\d+) from [^/\s]+/(\S+)")]
    private static partial Regex GitHubMergeSubject();

    [GeneratedRegex(@"^Merge (?:remote-tracking )?branch '([^']+)'")]
    private static partial Regex BranchMergeSubject();

    // A git trailer such as "Co-Authored-By: ..." is not a title.
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9-]*:\s")]
    private static partial Regex Trailer();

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

        var config = SforgeConfig.Locate(location);
        if (preRelease is not null && !config.AllowsPreReleases)
        {
            return Outcome.Error($"No {preRelease} plan: {PreReleasesForbidden}");
        }

        var git = new GitRunner(location.MainRoot);
        var develop = git.RemoteBranchExists(config.Remote, config.BaseBranch) ? $"{config.Remote}/{config.BaseBranch}" : config.BaseBranch;
        var tags = git.Run("tag", "--merged", develop, "--list", "v*", "--sort=-v:refname").Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()).ToList();
        var lastTag = LastRelease(git, config);
        var range = lastTag is null ? develop : $"{lastTag}..{develop}";

        var changes = Changes(git, range, config, pullRequests ?? DefaultLookup(config));
        var entries = changes.Entries;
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
        var leftOut = LeftOutWarning(changes.LeftOut);
        return Outcome.Ok(
            $"Last release: {lastTag ?? "none"}. Recommended: v{version} ({reason}; {entries.Count} change(s) since). The developer decides the version.\n\n{changelog}"
                + (leftOut is null ? string.Empty : $"\n{leftOut}\n"),
            new ReleaseRecommendation(lastTag, version, reason, entries, changelog, changes.LeftOut));
    }

    /// <summary>The refusal of every release command that would make a pre-release when the setting forbids them.</summary>
    internal const string PreReleasesForbidden =
        $"{SforgeConfig.FileName} sets \"preReleases\": false: this repository releases only final versions. "
        + "Release one with: sforge release start --version X.Y.Z";

    /// <summary>The platform's pull request titles: GitHub through gh; null elsewhere.</summary>
    internal static PullRequestLookup? DefaultLookup(SforgeConfig config) =>
        config.Platform == "github" ? root => GitHubPullRequests.Merged(root, config.BaseBranch) : null;

    /// <summary>One warning that lists the merges left out of the CHANGELOG, or null when none was.</summary>
    internal static string? LeftOutWarning(IReadOnlyList<string> leftOut) =>
        leftOut.Count == 0
            ? null
            : $"Left out of the changelog: {leftOut.Count} merge(s) without a type or a title; add them by hand if they belong:\n- "
              + string.Join("\n- ", leftOut);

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

    /// <summary>
    /// last-release-tag: the highest final tag <c>vX.Y.Z</c> merged into the main branch or the base branch (the remote
    /// ones when they exist), or into <paramref name="head"/>. A release is tagged on main's merge commit. The base
    /// branch lacks the tags of older releases: finish then merged the release branch back, not main.
    /// </summary>
    internal static string? LastRelease(GitRunner git, SforgeConfig config, string? head = null)
    {
        string Line(string branch) => git.RemoteBranchExists(config.Remote, branch) ? $"{config.Remote}/{branch}" : branch;
        var lines = new[] { Line(config.MainBranch), Line(config.BaseBranch), head }.OfType<string>().Distinct(StringComparer.Ordinal);
        return lines
            .SelectMany(line => git.TryRun("tag", "--merged", line, "--list", "v*").Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim()))
            .Where(t => FinalTag().IsMatch(t))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(Parse)
            .FirstOrDefault();
    }

    private static (int, int, int) Parse(string tag)
    {
        var m = FinalTag().Match(tag);
        return (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The changes on the first-parent line of the base branch (oldest first). A merge takes its type from the merged
    /// branch (<c>feat/x</c>, or the Git Flow <c>feature/x</c> and <c>bugfix/x</c>) and its line from the PR title in its
    /// body, else from <paramref name="pullRequests"/> by merge commit, else one line per conventional commit of the
    /// merged branch; a GitHub merge adds its number. Merges of release branches and of the main or base branch give no
    /// line; any other merge without a type or a title is listed in <see cref="ReleaseChanges.LeftOut"/>. Direct commits
    /// use conventional subjects.
    /// </summary>
    internal static ReleaseChanges Changes(GitRunner git, string range, SforgeConfig config, PullRequestLookup? pullRequests)
    {
        var entries = new List<ReleaseEntry>();
        var leftOut = new List<string>();
        var log = git.TryRun("log", "--first-parent", "--reverse", "--format=%H%x1f%P%x1f%s%x1f%b%x1e", range);
        if (!log.Success)
        {
            return new ReleaseChanges(entries, leftOut);
        }

        // Asked once, and only when a merge has no title of its own.
        var lookup = new Lazy<IReadOnlyDictionary<string, MergedPullRequest>?>(() => pullRequests?.Invoke(git.WorkingDirectory));
        foreach (var record in log.StdOut.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Trim('\n', '\r').Split('\x1f');
            if (parts.Length < 4)
            {
                continue;
            }

            var (sha, parents, subject, body) = (parts[0], parts[1].Trim().Split(' '), parts[2], parts[3]);
            var breaking = body.Contains("BREAKING CHANGE", StringComparison.Ordinal);
            if (parents.Length < 2)
            {
                var conventional = ConventionalSubject().Match(subject);
                if (conventional.Success)
                {
                    entries.Add(new ReleaseEntry(conventional.Groups[1].Value, conventional.Groups[4].Value,
                        breaking || conventional.Groups[3].Value == "!", sha[..7]));
                }

                continue;
            }

            var github = GitHubMergeSubject().Match(subject);
            var branch = github.Success ? github.Groups[2].Value
                : BranchMergeSubject().Match(subject) is { Success: true } local ? local.Groups[1].Value
                : null;
            if (branch is not null && IsReleaseLine(branch, config))
            {
                continue;
            }

            var type = branch is null ? null : BranchType().Match(branch.Split('/')[0]);
            var number = github.Success ? $" (#{github.Groups[1].Value})" : string.Empty;
            var title = BodyTitle(body);
            if (title is null && lookup.Value?.GetValueOrDefault(sha) is { } pullRequest)
            {
                title = pullRequest.Title;
                number = $" (#{pullRequest.Number})";
            }

            var before = entries.Count;
            if (type is { Success: true } && title is not null)
            {
                var conventional = ConventionalSubject().Match(title);
                entries.Add(new ReleaseEntry(TypeOf(type.Groups[1].Value), (conventional.Success ? conventional.Groups[4].Value : title) + number,
                    breaking || type.Groups[2].Value == "!" || conventional.Success && conventional.Groups[3].Value == "!", sha[..7]));
            }
            else if (type is { Success: true })
            {
                entries.AddRange(BranchCommits(git, parents[0], parents[1], number));
            }

            if (entries.Count == before)
            {
                leftOut.Add($"{sha[..7]} {subject}");
            }
        }

        return new ReleaseChanges(entries, leftOut);
    }

    /// <summary>Feature and bugfix are the Git Flow names of feat and fix.</summary>
    private static string TypeOf(string segment) => segment switch { "feature" => "feat", "bugfix" => "fix", _ => segment };

    /// <summary>A release branch, or the main or base branch merged back: their changes are already listed.</summary>
    private static bool IsReleaseLine(string branch, SforgeConfig config)
    {
        var name = branch.StartsWith(config.Remote + "/", StringComparison.Ordinal) ? branch[(config.Remote.Length + 1)..] : branch;
        return name.StartsWith("release/", StringComparison.Ordinal) || name == config.MainBranch || name == config.BaseBranch;
    }

    /// <summary>The PR title that GitHub and GitLab put in the first body line; trailers are not titles.</summary>
    private static string? BodyTitle(string body)
    {
        var first = body.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return first is null || !ConventionalSubject().IsMatch(first) && Trailer().IsMatch(first) ? null : first;
    }

    /// <summary>One entry per conventional commit of the merged branch, oldest first; other commits give none.</summary>
    private static IEnumerable<ReleaseEntry> BranchCommits(GitRunner git, string mainParent, string branchParent, string number)
    {
        var log = git.TryRun("log", "--no-merges", "--reverse", "--format=%H%x1f%s%x1f%b%x1e", $"{mainParent}..{branchParent}");
        if (!log.Success)
        {
            yield break;
        }

        foreach (var record in log.StdOut.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Trim('\n', '\r').Split('\x1f');
            var conventional = parts.Length < 3 ? null : ConventionalSubject().Match(parts[1]);
            if (conventional is { Success: true })
            {
                yield return new ReleaseEntry(conventional.Groups[1].Value, conventional.Groups[4].Value + number,
                    conventional.Groups[3].Value == "!" || parts[2].Contains("BREAKING CHANGE", StringComparison.Ordinal), parts[0][..7]);
            }
        }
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
