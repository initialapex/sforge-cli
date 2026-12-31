using System.Text;
using System.Text.RegularExpressions;
using Sforge.Core.Archive;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Release;

/// <summary>
/// The release flow (W-12, W-12a): <c>release start</c> opens a <c>release/vX.Y.Z</c> workshop with the version
/// set and the changelog written; <c>release tag</c> tags pre-releases; <c>release finish</c> merges a release or
/// hotfix into main, tags it, packages the tag, merges main back into develop, pushes, and cleans up. Finishing is
/// class A: without <c>--yes</c> it only lists the actions.
/// </summary>
public static partial class ReleaseService
{
    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+-.+$")]
    private static partial Regex PreReleaseVersion();

    [GeneratedRegex(@"^(release|hotfix)/v(\d+\.\d+\.\d+)$")]
    private static partial Regex ReleaseBranch();

    [GeneratedRegex("\"version\"\\s*:\\s*\"[^\"]*\"")]
    private static partial Regex JsonVersion();

    public static Outcome Start(string directory, string? version, DateTimeOffset now, string? scriptsFolder = null, string? packageScripts = null, PullRequestLookup? pullRequests = null)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var root = location.MainRoot;
        var config = SforgeConfig.Locate(location);
        if (version is not null && PreReleaseVersion().IsMatch(version.TrimStart('v')) && !config.AllowsPreReleases)
        {
            return Outcome.Error($"No release of {version}: {ReleasePlan.PreReleasesForbidden}");
        }

        if (version is null || !VersionPattern().IsMatch(version.TrimStart('v')))
        {
            var plan = ReleasePlan.Run(root, null, DateOnly.FromDateTime(now.Date));
            return Outcome.Error("release start needs --version X.Y.Z; the developer decides it (class B).\n" + plan.Message, plan.Data);
        }

        version = version.TrimStart('v');
        var git = new GitRunner(root);
        var branch = $"release/v{version}";
        var open = TaskService.FindWorkshops(root).FirstOrDefault(w => w.Branch.StartsWith("release/", StringComparison.Ordinal));
        if (open is not null)
        {
            return Outcome.Error($"The release {open.Branch} is still open in {open.Path}. Finish or abandon it first.");
        }

        if (git.HasRemote(config.Remote))
        {
            git.TryRun("fetch", "--quiet", config.Remote);
        }

        if (git.BranchExists(branch) || git.RemoteBranchExists(config.Remote, branch) || git.TryRun("rev-parse", "--verify", "--quiet", $"refs/tags/v{version}").Success)
        {
            return Outcome.Error($"{branch} or the tag v{version} already exists.");
        }

        var (baseRef, baseError) = TaskService.ResolveBase(git, config);
        if (baseRef is null)
        {
            return Outcome.Error(baseError!);
        }

        var id = TaskId.Create(DateOnly.FromDateTime(now.Date), $"release-v{version.Replace('.', '-')}");
        var worktree = Path.Combine(root, config.WorktreeRoot.Replace('/', Path.DirectorySeparatorChar), id.Value);
        git.Run("worktree", "add", "--no-track", "-b", branch, worktree, baseRef);

        // The version and the changelog, derived from what was merged (derive instead of sync).
        var task = new GitRunner(worktree);
        var changed = new List<string>();
        foreach (var file in config.VersionFiles)
        {
            var path = Path.Combine(worktree, file);
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path);
                var updated = JsonVersion().Replace(text, $"\"version\": \"{version}\"", 1);
                if (updated != text)
                {
                    File.WriteAllText(path, updated);
                    changed.Add(file);
                }
            }
        }

        var changes = ReleasePlan.Changes(task, ReleasePlan.LastRelease(task, config, "HEAD") is { } last ? $"{last}..HEAD" : "HEAD", config,
            pullRequests ?? ReleasePlan.DefaultLookup(config));
        var section = ReleasePlan.Changelog(version, DateOnly.FromDateTime(now.Date), changes.Entries);
        var changelogPath = Path.Combine(worktree, config.Changelog);
        var existing = File.Exists(changelogPath) ? File.ReadAllText(changelogPath).Replace("\r\n", "\n") : "# Changelog\n";
        File.WriteAllText(changelogPath, InsertSection(existing, section));
        changed.Add(config.Changelog);

        task.Run(["add", .. changed]);
        task.Run("commit", "-q", "-m", $"chore(release): v{version}", "-m", $"Sforge-Task: {id.Value}");

        var workshop = new Workshop(worktree);
        Directory.CreateDirectory(workshop.LocalFolder);
        File.WriteAllText(Path.Combine(workshop.LocalFolder, ".gitignore"), "*\n");
        File.WriteAllText(workshop.ReqPath, ReqFile.CreateSkeleton(id, TaskType.Chore, $"Release v{version}", branch, baseRef, now)
            .Replace("type: chore", "type: release")
            .Replace("phase: spec", "phase: verify")
            .Replace("## Goal\n\n", $"## Goal\n\nRelease v{version}: verify every case of the feature map, fix only what blocks the release, then finish.\n"));

        // Warn, never block: the version source and the copied generator scripts.
        var versioning = Sforge.Core.Versioning.VersionCheck.Inspect(worktree, config, scriptsFolder ?? Sforge.Core.Versioning.VersionCheck.DefaultScriptsFolder(),
            packageScripts ?? Sforge.Core.Versioning.VersionCheck.DefaultPackageScriptsFolder());
        var warnings = Sforge.Core.Versioning.VersionCheck.Warnings(versioning).ToList();
        if (ReleasePlan.LeftOutWarning(changes.LeftOut) is { } leftOut)
        {
            warnings.Add(leftOut);
        }

        var message = $"Started {branch} in {worktree}: set the version in {string.Join(", ", changed)}. Review the changelog, verify, then run sforge release finish.";
        if (warnings.Count > 0)
        {
            message += "\nWarnings:\n- " + string.Join("\n- ", warnings);
        }

        return Outcome.Ok(message, new { branch, worktree, version, changed, changelog = section, versioning, warnings });
    }

    /// <summary>Tags the next pre-release: alpha or beta on develop, rc on the open release branch.</summary>
    public static Outcome Tag(string directory, string kind, DateOnly today)
    {
        if (kind is not ("alpha" or "beta" or "rc"))
        {
            return Outcome.Error("release tag takes alpha, beta, or rc.");
        }

        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var config = SforgeConfig.Locate(location);
        if (!config.AllowsPreReleases)
        {
            return Outcome.Error($"No {kind} tag: {ReleasePlan.PreReleasesForbidden}");
        }

        var git = new GitRunner(location.MainRoot);
        string target;
        string version;
        if (kind == "rc")
        {
            var release = TaskService.FindWorkshops(location.MainRoot).FirstOrDefault(w => w.Branch.StartsWith("release/v", StringComparison.Ordinal));
            if (release is null)
            {
                return Outcome.Error("An rc tag goes on an open release branch; start one with sforge release start.");
            }

            target = release.Branch;
            version = release.Branch["release/v".Length..];
        }
        else
        {
            target = config.BaseBranch;
            version = (ReleasePlan.Run(location.MainRoot, null, today).Data as ReleaseRecommendation)?.Recommended ?? "0.1.0";
        }

        var existing = git.Run("tag", "--list", $"v{version}-{kind}*").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var tag = $"v{version}-{kind}{ReleasePlan.NextPreReleaseNumber(existing, version, kind)}";
        git.Run("tag", "-a", tag, "-m", $"Pre-release {tag}", target);
        return Outcome.Ok($"Tagged {tag} on {target}. Push it with: git push {config.Remote} {tag} (a pre-release tag needs no confirmation).",
            new { tag, target });
    }

    /// <summary>Lists, or with <paramref name="confirmed"/> runs, the class A actions that finish a release or hotfix.</summary>
    public static Outcome Finish(string directory, bool confirmed, Meeting.IProcessRunner? claude = null)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        // Inside a workshop: that one. In the main checkout: the only open release or hotfix workshop.
        var workshop = new Workshop(location.WorktreeTop);
        if (!workshop.IsWorkshop)
        {
            var open = TaskService.FindWorkshops(location.MainRoot).Where(w => ReleaseBranch().IsMatch(w.Branch)).ToList();
            if (open.Count != 1)
            {
                return Outcome.Error(open.Count == 0
                    ? "No release or hotfix workshop is open."
                    : "Several release or hotfix workshops are open; run release finish inside one: " + string.Join(", ", open.Select(w => w.Path)));
            }

            workshop = new Workshop(open[0].Path);
        }

        var root = location.MainRoot;
        var config = SforgeConfig.Locate(new RepoLocation(root, workshop.WorktreePath));
        var task = new GitRunner(workshop.WorktreePath);
        var branch = task.CurrentBranch() ?? string.Empty;
        var match = ReleaseBranch().Match(branch);
        if (!match.Success)
        {
            return Outcome.Error($"{branch} is not a release/vX.Y.Z or hotfix/vX.Y.Z branch.");
        }

        var version = match.Groups[2].Value;
        var tag = $"v{version}";
        var problems = new List<string>();
        var work = UncommittedWork.Read(workshop.WorktreePath);
        if (work.Files is not { } uncommitted)
        {
            problems.Add($"The workshop could not be checked for uncommitted changes: {work.Error}");
        }
        else if (uncommitted.Count > 0)
        {
            problems.Add($"The workshop has uncommitted changes:\n{UncommittedWork.Describe(uncommitted)}");
        }

        var changelog = Path.Combine(workshop.WorktreePath, config.Changelog);
        if (!File.Exists(changelog) || !File.ReadAllText(changelog).Contains($"## {tag} ", StringComparison.Ordinal))
        {
            problems.Add($"{config.Changelog} has no section for {tag}.");
        }

        var git = new GitRunner(root);
        var remote = git.HasRemote(config.Remote);
        var head = task.Run("rev-parse", "HEAD").Output.Trim();
        var (tagStep, moveTag, tagProblem) = PlanTag(git, config, remote ? config.Remote : null, tag, head);
        if (tagProblem is not null)
        {
            problems.Add(tagProblem);
        }

        var command = PackageCommand(task, config, workshop.WorktreePath, version);
        if (command.Error is not null)
        {
            problems.Add(command.Error);
        }

        if (problems.Count > 0)
        {
            return Outcome.Error("The release cannot finish yet:\n- " + string.Join("\n- ", problems));
        }

        var steps = new List<string>
        {
            $"merge {branch} into {config.MainBranch} (--no-ff)",
            tagStep,
            command.Start is null
                ? $"package {tag}: no package ({NoPackageCommand})"
                : $"package {tag} from a clean checkout of the tag ({command.Display}) into .sforge/packages/{tag}",
            $"merge {config.MainBranch} into {config.BaseBranch} (--no-ff)",
        };
        if (remote)
        {
            steps.Add($"push {config.MainBranch}, {config.BaseBranch}, and {tag} to {config.Remote}");
        }

        steps.Add($"remove the workshop and the branch {branch}" + (remote ? " (also on the remote)" : string.Empty));
        if (!confirmed)
        {
            var trial = command.Start is null ? string.Empty : "\n" + DescribeTrial(LoadPackages(workshop), head);
            return Outcome.NeedsConfirmation(
                $"Finishing {tag} does these class A actions:\n- " + string.Join("\n- ", steps) + trial + "\nAsk the developer; run again with --yes.",
                new { tag, steps });
        }

        IReadOnlyList<PackageFile> packages = [];
        string? stopped;
        try
        {
            var trailer = $"Sforge-Task: {ReqFile.Load(workshop.ReqPath).Id}";
            stopped = MergeInto(git, config.MainBranch, branch, trailer) ?? Tagged(git, config.MainBranch, tag, moveTag);
            if (stopped is null)
            {
                (packages, stopped) = PackageTag(root, tag);
            }

            stopped ??= MergeInto(git, config.BaseBranch, config.MainBranch, trailer);
        }
        catch (Exception ex)
        {
            stopped = ex.Message;
        }

        if (stopped is not null)
        {
            return Outcome.Error($"{stopped}\nNothing was pushed. Fix the cause (a fix of the release itself: commit it on {branch}), then run sforge release finish again: "
                + "it keeps the merges already done, and moves the local tag when the release has new commits.");
        }

        if (remote)
        {
            var pushed = git.TryRun("push", "-q", "--atomic", config.Remote, config.MainBranch, config.BaseBranch, tag);
            if (!pushed.Success)
            {
                return Outcome.Error($"The push of {config.MainBranch}, {config.BaseBranch}, and {tag} to {config.Remote} failed; the workshop was kept.\n{pushed.StdErr.Trim()}\n"
                    + $"Fix the cause (when {config.Remote} has newer commits, merge them into the local branch), then run sforge release finish again.");
            }
        }

        if (remote && git.RemoteBranchExists(config.Remote, branch))
        {
            git.TryRun("push", "-q", config.Remote, "--delete", branch);
        }

        var packageText = packages.Count == 0 ? string.Empty : $"\nPackages of {tag}:\n{Describe(packages)}";

        // Windows refuses to delete a folder that is a process's current directory, such as the shell that ran
        // this command inside the workshop, and a failed remove leaves a half-deleted folder. So when run inside
        // the workshop, keep it whole for sforge close; the release itself is done by now.
        var done = $"Released {tag}:\n- " + string.Join("\n- ", steps.Take(steps.Count - 1)) + packageText;
        var id = ReqFile.Load(workshop.ReqPath).Id;

        // archive-release: the req file and the threads go with the worktree, so archive them first.
        var archive = string.Empty;
        var info = TaskService.FindWorkshops(root).FirstOrDefault(w => RepoLocation.PathsEqual(w.Path, workshop.WorktreePath));
        if (info is not null)
        {
            var archived = TaskArchive.Write(root, config, info, ArchiveStatus.Released, null, null, DateTimeOffset.Now);
            if (archived.ExitCode != ExitCodes.Ok)
            {
                return Outcome.Ok($"{done}\n{archived.Message}\nThe workshop was kept. After that, from {root} run: sforge close {id}",
                    new { tag, steps, packages, cleanup = $"sforge close {id}" });
            }

            archive = "\n" + archived.Message;
            done += archive;
        }

        if (IsInside(location.WorktreeTop, workshop.WorktreePath))
        {
            return Outcome.Ok($"{done}\nThe workshop was kept because this command ran inside it. From the main checkout ({root}), run: sforge close {id}",
                new { tag, steps, packages, cleanup = $"sforge close {id}" });
        }

        // A role's background session runs in the workshop folder: stop it first (rc1).
        Meeting.RoleSessions.StopBackground(workshop.WorktreePath, root, claude ?? new Meeting.ProcessRunner());
        var removed = git.TryRun("worktree", "remove", "--force", workshop.WorktreePath);
        if (!removed.Success)
        {
            // release-finish-advice: with the archive written, a re-run of close finishes the clean-up with its safety check.
            var advice = info is not null && id is not null
                ? TaskService.RerunAdvice(root, "close", id)
                : $"Close what uses the folder, delete it, then from {root} run:\n  git worktree prune\n  git branch -D {branch}";
            return Outcome.Ok($"{done}\nRemoving the workshop failed ({removed.StdErr.Trim()}). {advice}",
                new { tag, steps, packages });
        }

        git.Run("branch", "-D", branch);
        return Outcome.Ok($"Released {tag}:\n- " + string.Join("\n- ", steps) + packageText + archive, new { tag, steps, packages });
    }

    /// <summary>
    /// What finish does with the tag. A finish that stopped after tagging is run again: the tag stays when it contains
    /// <paramref name="head"/>, else it moves to the new merge, but only when the remote says it does not have the tag.
    /// </summary>
    private static (string Step, bool Move, string? Problem) PlanTag(GitRunner git, SforgeConfig config, string? remote, string tag, string head)
    {
        var local = git.TryRun("rev-parse", "--verify", "--quiet", $"refs/tags/{tag}^{{commit}}");
        if (local.Success && !git.IsAncestor($"refs/tags/{tag}", config.MainBranch))
        {
            return (string.Empty, false, $"The tag {tag} already exists but is not on {config.MainBranch}.");
        }

        if (local.Success && git.IsAncestor(head, $"refs/tags/{tag}"))
        {
            return ($"keep the tag {tag} that is already on {config.MainBranch}", false, null);
        }

        var asked = remote is null ? null : git.TryRun("ls-remote", "--tags", remote, $"refs/tags/{tag}");
        if (asked is { Success: true, Output.Length: > 0 })
        {
            var why = local.Success ? "without the newest commits of this branch" : "which this repository lacks (git fetch --tags brings it)";
            return (string.Empty, false, $"{remote} already has the tag {tag}, {why}. A pushed tag is never moved: release the next version instead.");
        }

        if (!local.Success)
        {
            return ($"tag {tag} on {config.MainBranch}", false, null);
        }

        return asked is { Success: false }
            ? (string.Empty, false, $"Could not ask {remote} whether the tag {tag} was pushed, and it lacks the newest commits of this branch. A pushed tag is never moved: run again when {remote} answers.\n{asked.StdErr.Trim()}")
            : ($"move the local tag {tag} (not pushed) from {local.Output[..7]} to the new merge on {config.MainBranch}", true, null);
    }

    private static string DescribeTrial(PackageRecord? trial, string head) =>
        trial is null ? "No trial package was made (optional: sforge release package)."
        : trial.Commit.Equals(head, StringComparison.OrdinalIgnoreCase) ? $"A trial package was made from this commit ({head[..7]})."
        : $"The trial package is from an older commit ({trial.Commit[..7]}, HEAD is {head[..7]}).";

    /// <summary>Merges <paramref name="source"/> into <paramref name="target"/> where target is checked out, or in a temporary worktree.</summary>
    private static string? MergeInto(GitRunner git, string target, string source, string trailer)
    {
        return WithCheckout(git, target, checkout =>
        {
            var result = checkout.TryRun("merge", "--no-ff", "-q", "-m", $"Merge branch '{source}' into {target}", "-m", trailer, source);
            if (result.Success)
            {
                return null;
            }

            checkout.TryRun("merge", "--abort");
            return $"Merging {source} into {target} stopped: {(result.StdErr + result.StdOut).Trim()}\n"
                + $"For a conflict, merge {source} into {target} by hand (git merge --no-ff {source} on {target}) and commit the result; the next run keeps that merge.";
        });
    }

    /// <summary>Tags the branch; a tag that is already there stays unless <paramref name="move"/> is set (<see cref="PlanTag"/>).</summary>
    private static string? Tagged(GitRunner git, string branch, string tag, bool move)
    {
        if (!move && git.TryRun("rev-parse", "--verify", "--quiet", $"refs/tags/{tag}").Success)
        {
            return null;
        }

        string[] force = move ? ["-f"] : [];
        var result = git.TryRun(["tag", .. force, "-a", tag, "-m", $"Release {tag}", branch]);
        return result.Success ? null : $"Tagging {tag} failed: {result.StdErr.Trim()}";
    }

    /// <summary>Runs <paramref name="action"/> in the worktree that has <paramref name="branch"/> checked out, or in a temporary one.</summary>
    private static string? WithCheckout(GitRunner git, string branch, Func<GitRunner, string?> action)
    {
        var porcelain = git.Run("worktree", "list", "--porcelain").Output.Split('\n');
        string? path = null;
        for (var i = 0; i < porcelain.Length; i++)
        {
            if (porcelain[i].StartsWith("worktree ", StringComparison.Ordinal))
            {
                path = porcelain[i]["worktree ".Length..].Trim();
            }
            else if (porcelain[i].Trim() == $"branch refs/heads/{branch}" && path is not null)
            {
                var existing = new GitRunner(path);
                if (existing.Run("status", "--porcelain", "--untracked-files=no").Output.Length > 0)
                {
                    return $"{branch} is checked out in {path} with uncommitted changes; commit or stash them first.";
                }

                return action(existing);
            }
        }

        return WithTemporaryCheckout(git, [], branch, action);
    }

    /// <summary>Runs <paramref name="action"/> in a new worktree under the temp folder, removed again whatever happens.</summary>
    private static string? WithTemporaryCheckout(GitRunner git, string[] options, string reference, Func<GitRunner, string?> action)
    {
        var temp = Path.Combine(Path.GetTempPath(), "sforge-release-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            git.Run(["worktree", "add", "-q", .. options, temp, reference]);
            return action(new GitRunner(temp));
        }
        finally
        {
            git.TryRun("worktree", "remove", "--force", temp);
        }
    }

    private static bool IsInside(string path, string folder)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Puts the new section after the changelog's title, above earlier releases.</summary>
    internal static string InsertSection(string changelog, string section)
    {
        var lines = changelog.Split('\n').ToList();
        var titleIndex = lines.FindIndex(l => l.StartsWith("# ", StringComparison.Ordinal));
        var insertAt = titleIndex < 0 ? 0 : titleIndex + 1;
        var sb = new StringBuilder();
        sb.Append(string.Join("\n", lines.Take(insertAt)).TrimEnd('\n'));
        sb.Append(insertAt > 0 ? "\n\n" : string.Empty).Append(section.TrimEnd('\n')).Append("\n");
        var rest = string.Join("\n", lines.Skip(insertAt)).Trim('\n');
        if (rest.Length > 0)
        {
            sb.Append('\n').Append(rest).Append('\n');
        }

        return sb.ToString();
    }
}
