using System.Text.RegularExpressions;
using Sforge.Core.Archive;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;

namespace Sforge.Core.Tasks;

/// <summary>Options of <c>sforge start</c>.</summary>
public sealed record StartOptions(
    string Directory,
    string Type,
    string Name,
    string? Title,
    string? HotfixVersion,
    DateTimeOffset Now,
    string? PluginRoot = null,
    string? At = null);

/// <summary>One workshop as reported by <c>sforge list</c>.</summary>
public sealed record WorkshopInfo(
    string Id,
    string Title,
    string Type,
    string Phase,
    string Branch,
    string Path,
    string State,
    DateTimeOffset? StateUpdatedAt,
    IReadOnlyList<WorkshopSession> Sessions,
    WorkshopProgress? Progress = null);

/// <summary>Progress counts of a workshop for the app's list row: closed counts done and n/a steps.</summary>
public sealed record WorkshopProgress(int Closed, int Total, StepCount? Work);

/// <summary>Closed and total sub-steps of a study's work step.</summary>
public sealed record StepCount(int Closed, int Total);

/// <summary>One Claude Code session of a workshop as reported by <c>sforge list --json</c>; <c>Id</c> is its claude session id.</summary>
public sealed record WorkshopSession(string Id, string Role, string State, DateTimeOffset UpdatedAt);

/// <summary>Creates, lists, abandons, and closes workshops (W-02, W-07a, W-08b, W-11, T0-4b).</summary>
public static partial class TaskService
{
    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex VersionPattern();

    public static Outcome Start(StartOptions options)
    {
        if (!TaskTypes.TryParse(options.Type, out var type))
        {
            return Outcome.Error($"Unknown type '{options.Type}'. Use one of: {TaskTypes.Keys}.");
        }

        var nameError = TaskId.ValidateName(options.Name);
        if (nameError is not null)
        {
            return Outcome.Error($"Invalid name '{options.Name}': {nameError}");
        }

        if (type == TaskType.Hotfix && (options.HotfixVersion is null || !VersionPattern().IsMatch(options.HotfixVersion)))
        {
            return Outcome.Error("A hotfix needs --version X.Y.Z, the version that the hotfix releases.");
        }

        // study-only: the other types are merged into base, so they always start from it.
        if (options.At is not null && type != TaskType.Study)
        {
            return Outcome.Error($"--at is only for a study (--type study); a {type.ToKey()} starts from the base branch.");
        }

        var location = RepoLocation.Find(options.Directory);
        if (location is null)
        {
            return Outcome.Error($"{options.Directory} is not inside a git repository.");
        }

        var root = location.MainRoot;
        if (!SforgeConfig.IsSetUp(root))
        {
            return Outcome.Error($"sforge is not set up in {root}. Run /sforge:setup first.");
        }

        var config = SforgeConfig.Locate(location);
        var git = new GitRunner(root);
        var id = TaskId.Create(DateOnly.FromDateTime(options.Now.Date), options.Name);
        var branch = type == TaskType.Hotfix ? $"hotfix/v{options.HotfixVersion}" : $"{type.ToKey()}/{options.Name}";

        if (git.HasRemote(config.Remote))
        {
            // Best effort: an offline machine still starts from what it has.
            git.TryRun("fetch", "--quiet", config.Remote);
        }

        // W-11: a branch with the same name blocks the start.
        if (git.BranchExists(branch) || git.RemoteBranchExists(config.Remote, branch))
        {
            return Outcome.Error($"The branch '{branch}' already exists. Choose another name, or continue that task.");
        }

        var worktreePath = Path.Combine(root, config.WorktreeRoot.Replace('/', Path.DirectorySeparatorChar), id.Value);
        if (Directory.Exists(worktreePath))
        {
            return Outcome.Error($"The folder {worktreePath} already exists.");
        }

        var (baseRef, baseError) = type == TaskType.Hotfix ? LatestReleaseTag(git, config) : ResolveBase(git, config);
        if (baseRef is null)
        {
            return Outcome.Error(baseError!);
        }

        // review-ref: a study records the commit it starts at, and its worktree starts at that commit.
        string? at = null;
        if (type == TaskType.Study)
        {
            at = ResolveCommit(git, config, options.At ?? baseRef);
            if (at is null)
            {
                return Outcome.Error($"'{options.At ?? baseRef}' is neither a local nor a '{config.Remote}' branch, tag, or commit.");
            }
        }

        git.Run("worktree", "add", "--no-track", "-b", branch, worktreePath, at ?? baseRef);

        var workshop = new Workshop(worktreePath);
        Directory.CreateDirectory(workshop.LocalFolder);

        // The folder ignores itself, so it stays out of git even before .gitignore is committed (T3-b).
        File.WriteAllText(Path.Combine(workshop.LocalFolder, ".gitignore"), "*\n");
        var title = string.IsNullOrWhiteSpace(options.Title) ? options.Name : options.Title.Trim();
        File.WriteAllText(workshop.ReqPath, ReqFile.CreateSkeleton(id, type, title, branch, baseRef, options.Now, at));

        // The playbook goes into Progress verbatim (T3-e); without the plugin folder, the skill runs progress init later.
        var progress = options.PluginRoot is null ? null : WorkshopCommands.InitProgress(workshop, options.PluginRoot);
        var progressNote = progress is { ExitCode: ExitCodes.Ok } ? $" {progress.Message}" : " Progress is empty: run sforge progress init.";

        return Outcome.Ok(
            $"Started {id.Value}: branch {branch} {StartPoint(options.At, baseRef, at)}, worktree {worktreePath}.{progressNote}",
            new { id = id.Value, type = type.ToKey(), branch, baseRef, worktree = worktreePath, req = workshop.ReqPath,
                  progress = progress?.ExitCode == ExitCodes.Ok, at });
    }

    /// <summary>Where a workshop starts, for the start message: the base, or the ref and commit a study starts at.</summary>
    private static string StartPoint(string? atRef, string baseRef, string? at) =>
        at is null ? $"from {baseRef}" : $"at {atRef ?? baseRef} ({at[..Math.Min(12, at.Length)]})";

    /// <summary>The full sha of the commit <paramref name="reference"/> names, locally or on the remote; null when none.</summary>
    private static string? ResolveCommit(GitRunner git, SforgeConfig config, string reference)
    {
        foreach (var candidate in new[] { reference, $"{config.Remote}/{reference}" })
        {
            var result = git.TryRun("rev-parse", "--verify", "--quiet", candidate + "^{commit}");
            if (result.Success && result.Output.Trim().Length > 0)
            {
                return result.Output.Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// The unfinished workshops with their state. With <paramref name="claude"/> the state of each session is checked
    /// with claude; without it, it is what the session files say.
    /// </summary>
    public static Outcome List(string directory, ClaudeSessions? claude = null)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        IReadOnlyList<WorkshopInfo> workshops = FindWorkshops(location.MainRoot);
        workshops = claude?.WithRealStates(workshops) ?? workshops;
        if (workshops.Count == 0)
        {
            return Outcome.Ok("No unfinished workshops.", new { workshops });
        }

        var lines = workshops.Select(w => $"{w.Id}  {w.Type,-8} {w.Phase,-10} {w.State,-8} {w.Branch}  {w.Title}");
        return Outcome.Ok(string.Join("\n", lines), new { workshops });
    }

    /// <summary>Lists the task worktrees that hold a req file.</summary>
    public static List<WorkshopInfo> FindWorkshops(string mainRoot)
    {
        var config = SforgeConfig.Locate(mainRoot);
        var worktreeRoot = RepoLocation.Normalize(Path.Combine(mainRoot, config.WorktreeRoot));
        var git = new GitRunner(mainRoot);
        var porcelain = git.Run("worktree", "list", "--porcelain").Output;

        var result = new List<WorkshopInfo>();
        string? path = null;
        string? branch = null;
        foreach (var raw in porcelain.Split('\n').Append(string.Empty))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                path = RepoLocation.Normalize(line["worktree ".Length..]);
                branch = null;
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                branch = line["branch ".Length..].Replace("refs/heads/", string.Empty);
            }
            else if (line.Length == 0 && path is not null)
            {
                var inRoot = path.StartsWith(worktreeRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                var workshop = new Workshop(path);
                if (inRoot && workshop.IsWorkshop)
                {
                    var req = ReqFile.Load(workshop.ReqPath);
                    var sessions = SessionStates.LoadAll(workshop);
                    result.Add(new WorkshopInfo(
                        req.Id ?? Path.GetFileName(path),
                        req.Title ?? string.Empty,
                        req.Type ?? string.Empty,
                        req.Phase ?? string.Empty,
                        branch ?? req.Branch ?? string.Empty,
                        path,
                        SessionStates.Aggregate(sessions),
                        sessions.Count == 0 ? null : sessions.Max(s => s.UpdatedAt),
                        sessions.OrderByDescending(s => s.UpdatedAt).ThenBy(s => s.SessionId, StringComparer.Ordinal)
                            .Select(s => new WorkshopSession(s.SessionId, s.Role, s.State, s.UpdatedAt)).ToList(),
                        ProgressOf(req)));
                }

                path = null;
            }
        }

        return result.OrderBy(w => w.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The Progress counts of a req file (list-json): closed (done and n/a) and total steps, and the work step's
    /// sub-steps when exactly one top-level step names phase `work`.
    /// </summary>
    private static WorkshopProgress ProgressOf(ReqFile req)
    {
        var steps = ProgressList.Parse(ReqDocument.Section(req.Body, "Progress")?.Text ?? string.Empty);
        StepCount? work = null;
        if (ProgressList.PhaseStep(steps, Phases.Work).Step is { } step)
        {
            var (start, end) = ProgressList.SubSteps(steps, steps.IndexOf(step));
            work = new StepCount(Closed(steps[start..end]), end - start);
        }

        return new WorkshopProgress(Closed(steps), steps.Count, work);

        static int Closed(IEnumerable<ProgressStep> steps) =>
            steps.Count(s => s.Status is StepStatus.Done or StepStatus.NotApplicable);
    }

    /// <summary>
    /// Deletes a task that will not be merged (W-07a). Without <paramref name="confirmed"/> it only
    /// reports the commits that would be lost, so the developer can decide.
    /// </summary>
    public static Outcome Abandon(string directory, string id, bool confirmed, string? reason = null, Meeting.IProcessRunner? claude = null)
    {
        var found = FindOne(directory, id, out var mainRoot, out var workshop);
        if (found is not null)
        {
            return found;
        }

        var config = SforgeConfig.Locate(mainRoot!);
        var git = new GitRunner(mainRoot!);
        var lost = UnmergedCommits(git, config, workshop!.Branch);
        var keep = string.IsNullOrWhiteSpace(reason)
            ? "Without --reason nothing is kept."
            : $"With the reason, the task is archived in {Path.Combine(TaskArchive.RootFor(config, mainRoot!), workshop.Id)} first.";
        if (!confirmed)
        {
            var list = lost.Count == 0 ? "no commits" : $"{lost.Count} commit(s):\n  " + string.Join("\n  ", lost);
            return Outcome.NeedsConfirmation(
                $"Abandoning {workshop.Id} deletes the worktree {workshop.Path} and the branch {workshop.Branch} with {list}\n" +
                keep + "\nAsk the developer; run again with --yes to delete.",
                new { id = workshop.Id, branch = workshop.Branch, worktree = workshop.Path, lostCommits = lost });
        }

        // abandon-reason (ROLE-09): a reason keeps the record; without one nothing is kept.
        var archived = string.Empty;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            var archive = TaskArchive.Write(mainRoot!, config, workshop, ArchiveStatus.Abandoned, reason, null, DateTimeOffset.Now);
            if (archive.ExitCode != ExitCodes.Ok)
            {
                return archive;
            }

            archived = " " + archive.Message;
        }

        if (RemoveWorkshop(git, mainRoot!, workshop, claude, archived.Trim()) is { } failed)
        {
            return failed;
        }

        return Outcome.Ok($"Abandoned {workshop.Id}: removed {workshop.Path} and the branch {workshop.Branch}.{archived}",
            new { id = workshop.Id, branch = workshop.Branch, lostCommits = lost });
    }

    /// <summary>
    /// Stops the workshop's background role sessions, which run in its folder (Windows does not delete a folder
    /// a process uses), then removes the worktree and the branch. An error outcome, keeping the branch, when the
    /// folder cannot be removed.
    /// </summary>
    private static Outcome? RemoveWorkshop(GitRunner git, string mainRoot, WorkshopInfo workshop, Meeting.IProcessRunner? claude, string done)
    {
        Meeting.RoleSessions.StopBackground(workshop.Path, mainRoot, claude ?? new Meeting.ProcessRunner());
        var removed = git.TryRun("worktree", "remove", "--force", workshop.Path);
        if (!removed.Success)
        {
            var before = done.Length > 0 ? done + " " : string.Empty;
            return Outcome.Error(
                $"{before}Removing the worktree {workshop.Path} failed: {removed.StdErr.Trim()}\n" +
                $"Close what uses the folder (a shell or a program started in it), delete the folder, then from {mainRoot} run:\n" +
                $"  git worktree prune\n  git branch -D {workshop.Branch}",
                new { id = workshop.Id, branch = workshop.Branch, worktree = workshop.Path });
        }

        git.Run("branch", "-D", workshop.Branch);
        return null;
    }

    /// <summary>
    /// Archives a task that is merged into the base branch, then removes its worktree and branch (W-08b,
    /// archive-scope). <paramref name="pullRequest"/> finds the PR link; without it, gh on a github repository.
    /// </summary>
    public static Outcome Close(string directory, string id, PullRequestUrlLookup? pullRequest = null, Meeting.IProcessRunner? claude = null)
    {
        var found = FindOne(directory, id, out var mainRoot, out var workshop);
        if (found is not null)
        {
            return found;
        }

        var config = SforgeConfig.Locate(mainRoot!);
        var git = new GitRunner(mainRoot!);
        if (git.HasRemote(config.Remote))
        {
            git.TryRun("fetch", "--quiet", config.Remote);
        }

        var study = workshop!.Type == TaskType.Study.ToKey();
        if (study)
        {
            if (StudyCloseRefusal(git, workshop) is { } refused)
            {
                return refused;
            }
        }
        else
        {
            var lost = UnmergedCommits(git, config, workshop.Branch);
            if (lost.Count > 0)
            {
                return Outcome.Error(
                    $"{workshop.Branch} has {lost.Count} commit(s) that are not in '{config.BaseBranch}'. Close a task only after its PR is merged.",
                    new { id = workshop.Id, unmergedCommits = lost });
            }
        }

        // archive-first: nothing is deleted until the archive is written. A release or hotfix workshop that release
        // finish kept (it ran inside it) is closed here and archived as released; a study ends in its report.
        var released = workshop.Branch.StartsWith("release/", StringComparison.Ordinal) || workshop.Branch.StartsWith("hotfix/", StringComparison.Ordinal);
        var status = study ? ArchiveStatus.Reported : released ? ArchiveStatus.Released : ArchiveStatus.Merged;
        var lookup = study ? null : pullRequest ?? (config.Platform == "github" ? Release.GitHubPullRequests.MergedUrl : null);
        var archive = TaskArchive.Write(mainRoot!, config, workshop, status, null,
            TaskArchive.PullRequestOf(lookup, mainRoot!, workshop.Branch), DateTimeOffset.Now);
        if (archive.ExitCode != ExitCodes.Ok)
        {
            return archive;
        }

        // The merge (or, for a study, the absence of own commits) is verified above, so a forced branch delete loses nothing.
        if (RemoveWorkshop(git, mainRoot!, workshop, claude, archive.Message) is { } failed)
        {
            return failed;
        }

        return Outcome.Ok($"Closed {workshop.Id}: removed {workshop.Path} and the branch {workshop.Branch}. {archive.Message}",
            new { id = workshop.Id, branch = workshop.Branch, archive = archive.Data });
    }

    private static Outcome? FindOne(string directory, string id, out string? mainRoot, out WorkshopInfo? workshop)
    {
        mainRoot = null;
        workshop = null;
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        mainRoot = location.MainRoot;
        workshop = FindWorkshops(mainRoot).FirstOrDefault(w =>
            string.Equals(w.Id, id, StringComparison.Ordinal) || string.Equals(w.Branch, id, StringComparison.Ordinal));
        if (workshop is null)
        {
            return Outcome.Error($"No workshop '{id}'. Run sforge list to see the workshops.");
        }

        if (RepoLocation.PathsEqual(location.WorktreeTop, workshop.Path))
        {
            return Outcome.Error("Run this from the main checkout or another folder, not from inside the workshop itself.");
        }

        return null;
    }

    /// <summary>
    /// Why a study may not close yet, or null (study-close): it keeps no commits beyond its start commit <c>at</c>,
    /// which is never merged into base when it is a PR head, and its report needs a close summary.
    /// </summary>
    private static Outcome? StudyCloseRefusal(GitRunner git, WorkshopInfo workshop)
    {
        var task = new Workshop(workshop.Path);
        var at = ReqFile.Load(task.ReqPath).At;
        if (string.IsNullOrWhiteSpace(at))
        {
            return Outcome.Error($"The req file of the study {workshop.Id} has no `at:` (its start commit), so its own commits cannot be found.");
        }

        var log = git.TryRun("log", "--format=%h %s", $"{at}..{workshop.Branch}");
        if (!log.Success)
        {
            return Outcome.Error($"Listing the commits of {workshop.Branch} since {at} failed: {log.StdErr.Trim()}");
        }

        var own = log.Output.Length == 0 ? [] : log.Output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (own.Count > 0)
        {
            return Outcome.Error(
                $"{workshop.Branch} has {own.Count} commit(s) of its own beyond its start commit {at}:\n  " + string.Join("\n  ", own) +
                "\nA study keeps no commits of its own: move them to a task branch (or drop them), then close again.",
                new { id = workshop.Id, ownCommits = own });
        }

        return ReportCheck.HasCloseSummary(task)
            ? null
            : Outcome.Error(
                $"{ReportCheck.RelativePath} of {workshop.Id} needs a data-close-summary section with text before the study closes.",
                new { id = workshop.Id });
    }

    /// <summary>Commits on <paramref name="branch"/> that no base branch ref (local or remote) contains.</summary>
    private static List<string> UnmergedCommits(GitRunner git, SforgeConfig config, string branch)
    {
        var args = new List<string> { "log", "--format=%h %s", branch, "--not" };
        if (git.BranchExists(config.BaseBranch))
        {
            args.Add(config.BaseBranch);
        }

        if (git.RemoteBranchExists(config.Remote, config.BaseBranch))
        {
            args.Add($"{config.Remote}/{config.BaseBranch}");
        }

        var output = git.Run([.. args]).Output;
        return output.Length == 0 ? [] : output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
    }

    /// <summary>
    /// Picks the start point among the local and the remote base branch: the one that contains the other,
    /// so neither unpushed local commits nor newer remote commits are left out.
    /// </summary>
    internal static (string? Ref, string? Error) ResolveBase(GitRunner git, SforgeConfig config)
    {
        var local = git.BranchExists(config.BaseBranch) ? config.BaseBranch : null;
        var remote = git.RemoteBranchExists(config.Remote, config.BaseBranch) ? $"{config.Remote}/{config.BaseBranch}" : null;
        if (local is null && remote is null)
        {
            return (null, $"The base branch '{config.BaseBranch}' exists neither locally nor on '{config.Remote}'.");
        }

        if (local is null || remote is null)
        {
            return (local ?? remote, null);
        }

        if (git.IsAncestor(remote, local))
        {
            return (local, null);
        }

        return git.IsAncestor(local, remote)
            ? (remote, null)
            : (null, $"The local '{local}' and '{remote}' have diverged. Ask the developer which one to start from, or reconcile them first.");
    }

    /// <summary>The newest final release tag (vX.Y.Z without a pre-release suffix) on the main branch.</summary>
    private static (string? Ref, string? Error) LatestReleaseTag(GitRunner git, SforgeConfig config)
    {
        var main = git.BranchExists(config.MainBranch)
            ? config.MainBranch
            : git.RemoteBranchExists(config.Remote, config.MainBranch) ? $"{config.Remote}/{config.MainBranch}" : null;
        var tags = main is null ? null : git.TryRun("tag", "--merged", main, "--list", "v*", "--sort=-v:refname");
        var tag = tags is { Success: true }
            ? tags.Output.Split('\n').Select(t => t.Trim()).FirstOrDefault(t => ReleaseTagPattern().IsMatch(t))
            : null;
        return tag is null
            ? (null, $"No release tag vX.Y.Z was found on '{config.MainBranch}'; a hotfix starts from the latest one.")
            : (tag, null);
    }

    [GeneratedRegex(@"^v\d+\.\d+\.\d+$")]
    private static partial Regex ReleaseTagPattern();
}
