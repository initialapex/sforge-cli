using System.Text.Json;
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
    string? At = null,
    string? Issue = null,
    Meeting.IProcessRunner? Tracker = null);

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

        // issue-to-task: the issue is read before anything is created, so a missing one leaves no branch or worktree.
        Issues.TrackerIssue? issue = null;
        if (options.Issue is not null)
        {
            (issue, var issueError, _) = Issues.IssueCommands.Read(root, options.Issue, options.Tracker ?? new Meeting.ProcessRunner());
            if (issue is null)
            {
                return issueError!;
            }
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
        var title = !string.IsNullOrWhiteSpace(options.Title) ? options.Title.Trim()
            : !string.IsNullOrWhiteSpace(issue?.Title) ? issue.Title.Trim()
            : options.Name;
        File.WriteAllText(workshop.ReqPath, ReqFile.CreateSkeleton(id, type, title, branch, baseRef, options.Now, at, issue?.Url));

        // The playbook goes into Progress verbatim (T3-e); without the plugin folder, the skill runs progress init later.
        var progress = options.PluginRoot is null ? null : WorkshopCommands.InitProgress(workshop, options.PluginRoot);
        var progressNote = progress is { ExitCode: ExitCodes.Ok } ? $" {progress.Message}" : " Progress is empty: run sforge progress init.";
        var issueNote = issue is null ? string.Empty : $" Linked issue #{issue.Number}.";

        return Outcome.Ok(
            $"Started {id.Value}: branch {branch} {StartPoint(options.At, baseRef, at)}, worktree {worktreePath}.{issueNote}{progressNote}",
            new { id = id.Value, type = type.ToKey(), branch, baseRef, worktree = worktreePath, req = workshop.ReqPath,
                  progress = progress?.ExitCode == ExitCodes.Ok, at, issue = issue?.Url });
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
    /// reports the commits and the uncommitted files that would be lost, so the developer can decide.
    /// </summary>
    public static Outcome Abandon(string directory, string id, bool confirmed, string? reason = null, Meeting.IProcessRunner? claude = null)
    {
        var found = FindOne(directory, id, out var mainRoot, out var workshop);
        if (found is not null)
        {
            // rerun-record: no workshop, but an abandon may have started and then failed to remove its folder.
            return mainRoot is not null && workshop is null ? FinishPartialAbandon(mainRoot, id, confirmed) ?? found : found;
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
            var work = UncommittedWork.Read(workshop.Path);
            return Outcome.NeedsConfirmation(
                $"Abandoning {workshop.Id} deletes the worktree {workshop.Path} and the branch {workshop.Branch} with {list}\n" +
                UncommittedNote(work) + keep + "\nAsk the developer; run again with --yes to delete.",
                new
                {
                    id = workshop.Id, branch = workshop.Branch, worktree = workshop.Path, lostCommits = lost,
                    uncommitted = work.Files, statusError = work.Error,
                });
        }

        // abandon-reason (ROLE-09): a reason keeps the record; without one nothing is kept.
        var archived = string.Empty;
        string? archiveFolder = null;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            var archive = TaskArchive.Write(mainRoot!, config, workshop, ArchiveStatus.Abandoned, reason, null, DateTimeOffset.Now);
            if (archive.ExitCode != ExitCodes.Ok)
            {
                return archive;
            }

            archived = " " + archive.Message;
            archiveFolder = Path.Combine(TaskArchive.RootFor(config, mainRoot!), workshop.Id);
        }

        // rerun-record: git drops the worktree's admin entry before it fails on a folder in use, so this record is
        // the only way a re-run finds the leftover folder and branch.
        var recordPath = AbandonRecordPath(mainRoot!, workshop.Id);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(recordPath)!);
            File.WriteAllText(recordPath,
                JsonSerializer.Serialize(new AbandonRecord(workshop.Id, workshop.Branch, workshop.Path, archiveFolder), RecordJson) + "\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Outcome.Error($"Could not write {recordPath}: {exception.Message} Nothing was deleted.", new { id = workshop.Id });
        }

        if (RemoveWorkshop(git, mainRoot!, workshop, claude, archived.Trim(), RerunAdvice(mainRoot!, "abandon", workshop.Id)) is { } failed)
        {
            return failed;
        }

        File.Delete(recordPath);
        return Outcome.Ok($"Abandoned {workshop.Id}: removed {workshop.Path} and the branch {workshop.Branch}.{archived}",
            new { id = workshop.Id, branch = workshop.Branch, lostCommits = lost });
    }

    /// <summary>The lines of an abandon preview about the uncommitted files; empty when there are none.</summary>
    private static string UncommittedNote(UncommittedWork work) => work.Files switch
    {
        null => $"Could not check for uncommitted files, which would be lost too: {work.Error}\n",
        [] => string.Empty,
        var files => $"{files.Count} uncommitted file(s) would be lost too:\n{UncommittedWork.Describe(files)}\n",
    };

    /// <summary>What a confirmed abandon is deleting, kept until it completes (rerun-record).</summary>
    private sealed record AbandonRecord(string Id, string Branch, string Worktree, string? Archive);

    private static readonly JsonSerializerOptions RecordJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private static string AbandonRecordPath(string mainRoot, string id) =>
        Path.Combine(mainRoot, Workshop.LocalFolderName, "abandoning", id + ".json");

    /// <summary>
    /// Finishes an abandon that could not remove its worktree folder (rerun-record, rerun-confirm, rerun-archive): asks
    /// again without <paramref name="confirmed"/>, then deletes the leftover folder, the worktree admin entries, and the
    /// branch, never touching the archive. Null when <paramref name="id"/> has no abandon record.
    /// </summary>
    private static Outcome? FinishPartialAbandon(string mainRoot, string id, bool confirmed)
    {
        var path = AbandonRecordPath(mainRoot, id);
        if (!TaskId.TryParse(id, out _) || !File.Exists(path))
        {
            return null;
        }

        AbandonRecord? record;
        try
        {
            record = JsonSerializer.Deserialize<AbandonRecord>(File.ReadAllText(path), RecordJson);
        }
        catch (JsonException exception)
        {
            return Outcome.Error($"The abandon record {path} is not readable: {exception.Message}", new { id });
        }

        if (record is null)
        {
            return Outcome.Error($"The abandon record {path} is empty.", new { id });
        }

        var (branch, folder) = (record.Branch, record.Worktree);
        var kept = record.Archive is null ? string.Empty : $" Kept the archive {record.Archive}.";
        var git = new GitRunner(mainRoot);
        var hasBranch = git.BranchExists(branch);
        var hasFolder = Directory.Exists(folder);
        if (!hasBranch && !hasFolder)
        {
            File.Delete(path);
            return Outcome.Ok($"{id} is already abandoned.{kept}", new { id, archive = record.Archive });
        }

        if (!confirmed)
        {
            var lost = hasBranch ? UnmergedCommits(git, SforgeConfig.Locate(mainRoot), branch) : [];
            var list = lost.Count == 0 ? "no commits" : $"{lost.Count} commit(s):\n  " + string.Join("\n  ", lost);
            var deletes = string.Join(" and ",
                new[] { hasFolder ? $"the leftover folder {folder}" : null, hasBranch ? $"the branch {branch} with {list}" : null }.OfType<string>());

            // git no longer knows a leftover folder, so its state is not readable; without a folder there is nothing to lose.
            var work = hasFolder ? UncommittedWork.Read(folder) : new UncommittedWork([], null);
            return Outcome.NeedsConfirmation(
                $"Finishing the abandon of {id} deletes {deletes}\n{UncommittedNote(work)}Ask the developer; run again with --yes to delete.",
                new { id, branch, worktree = folder, lostCommits = lost, uncommitted = work.Files, statusError = work.Error });
        }

        if (hasFolder)
        {
            if (IsListedWorktree(git, folder))
            {
                return Outcome.Error($"{folder} is still a git worktree, so sforge does not delete it. Run sforge list to see the workshops.",
                    new { id, worktree = folder });
            }

            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Outcome.Error(
                    $"Removing the leftover folder {folder} of {id} failed: {exception.Message}\n{RerunAdvice(mainRoot, "abandon", id)}",
                    new { id, branch, worktree = folder });
            }
        }

        git.TryRun("worktree", "prune");
        if (hasBranch)
        {
            git.Run("branch", "-D", branch);
        }

        File.Delete(path);
        var removed = string.Join(" and ", new[] { hasFolder ? folder : null, hasBranch ? $"the branch {branch}" : null }.OfType<string>());
        return Outcome.Ok($"Finished abandoning {id}: removed {removed}.{kept}", new { id, branch, worktree = folder, archive = record.Archive });
    }

    /// <summary>
    /// Stops the workshop's background role sessions, which run in its folder (Windows does not delete a folder
    /// a process uses), then removes the worktree and the branch. An error outcome, keeping the branch, when the
    /// folder cannot be removed; <paramref name="advice"/> tells the developer what to do then.
    /// </summary>
    private static Outcome? RemoveWorkshop(GitRunner git, string mainRoot, WorkshopInfo workshop, Meeting.IProcessRunner? claude, string done,
        string advice)
    {
        Meeting.RoleSessions.StopBackground(workshop.Path, mainRoot, claude ?? new Meeting.ProcessRunner());
        var removed = git.TryRun("worktree", "remove", "--force", workshop.Path);
        if (!removed.Success)
        {
            var before = done.Length > 0 ? done + " " : string.Empty;
            return Outcome.Error(
                $"{before}Removing the worktree {workshop.Path} failed: {removed.StdErr.Trim()}\n{advice}",
                new { id = workshop.Id, branch = workshop.Branch, worktree = workshop.Path });
        }

        git.Run("branch", "-D", workshop.Branch);
        return null;
    }

    /// <summary>
    /// Archives a task that is merged into the base branch, then removes its worktree and branch (W-08b,
    /// archive-scope). <paramref name="pullRequest"/> finds the PR link; without it, gh on a github repository.
    /// Uncommitted files refuse the close unless <paramref name="discardUncommitted"/>; a study discards its trials.
    /// </summary>
    public static Outcome Close(string directory, string id, PullRequestUrlLookup? pullRequest = null, Meeting.IProcessRunner? claude = null,
        Meeting.IProcessRunner? tracker = null, bool discardUncommitted = false)
    {
        var found = FindOne(directory, id, out var mainRoot, out var workshop);
        if (found is not null)
        {
            // rerun-record: no workshop, but a close may have archived the task and then failed to remove its folder.
            return mainRoot is not null && workshop is null ? FinishPartialClose(mainRoot, id) ?? found : found;
        }

        var config = SforgeConfig.Locate(mainRoot!);
        var git = new GitRunner(mainRoot!);
        if (git.HasRemote(config.Remote))
        {
            git.TryRun("fetch", "--quiet", config.Remote);
        }

        var study = workshop!.Type == TaskType.Study.ToKey();
        var refused = study ? StudyCloseRefusal(git, workshop) : UnmergedRefusal(git, config, workshop.Id, workshop.Branch);
        if (refused is not null)
        {
            return refused;
        }

        var work = UncommittedWork.Read(workshop.Path);
        if (work.Files is not { } discarded)
        {
            return Outcome.Error(
                $"Could not check {workshop.Path} for uncommitted files, so nothing was deleted: {work.Error}\n" +
                $"Fix the cause and close again, or drop the task with sforge abandon {workshop.Id}.",
                new { id = workshop.Id, branch = workshop.Branch, worktree = workshop.Path, reason = "status-unreadable", detail = work.Error });
        }

        if (discarded.Count > 0 && !study && !discardUncommitted)
        {
            return Outcome.NeedsConfirmation(
                $"{workshop.Path} has {discarded.Count} uncommitted file(s) that the close would delete:\n{UncommittedWork.Describe(discarded)}\n" +
                $"Ask the developer; to delete them, run sforge close {workshop.Id} --discard-uncommitted.",
                new { id = workshop.Id, branch = workshop.Branch, worktree = workshop.Path, reason = "uncommitted", uncommitted = discarded });
        }

        // archive-first: nothing is deleted until the archive is written. A release or hotfix workshop that release
        // finish kept (it ran inside it) is closed here and archived as released; a study ends in its report.
        var released = workshop.Branch.StartsWith("release/", StringComparison.Ordinal) || workshop.Branch.StartsWith("hotfix/", StringComparison.Ordinal);
        var status = study ? ArchiveStatus.Reported : released ? ArchiveStatus.Released : ArchiveStatus.Merged;
        var lookup = study ? null : pullRequest ?? (config.Platform == "github" ? Release.GitHubPullRequests.MergedUrl : null);
        var pullRequestUrl = TaskArchive.PullRequestOf(lookup, mainRoot!, workshop.Branch);

        // issue-close: the linked issue is read from the req file now, before the worktree that holds it is removed.
        var issueUrl = study ? null : ReqFile.Load(new Workshop(workshop.Path).ReqPath).Get(Issues.IssueCommands.ReqKey);
        var archive = TaskArchive.Write(mainRoot!, config, workshop, status, null, pullRequestUrl, DateTimeOffset.Now);
        if (archive.ExitCode != ExitCodes.Ok)
        {
            return archive;
        }

        // The merge (or, for a study, the absence of own commits) is verified above, so a forced branch delete loses nothing.
        // A failed removal may have deleted some of the discarded files already, so it lists them too.
        var discardNote = discarded.Count == 0
            ? string.Empty
            : $"\nDiscarded {discarded.Count} uncommitted file(s):\n{UncommittedWork.Describe(discarded)}";
        if (RemoveWorkshop(git, mainRoot!, workshop, claude, archive.Message, RerunAdvice(mainRoot!, "close", workshop.Id)) is { } failed)
        {
            return failed with { Message = failed.Message + discardNote };
        }

        // A task merged into develop is not closed by its Closes #N line on GitHub, so close closes the issue; a failure
        // never fails the close, it is only reported.
        var issueNote = string.IsNullOrWhiteSpace(issueUrl)
            ? string.Empty
            : " " + Issues.IssueCommands.CloseLinked(mainRoot!, issueUrl, pullRequestUrl, workshop.Branch, tracker ?? new Meeting.ProcessRunner());
        return Outcome.Ok($"Closed {workshop.Id}: removed {workshop.Path} and the branch {workshop.Branch}. {archive.Message}{issueNote}{discardNote}",
            new { id = workshop.Id, branch = workshop.Branch, archive = archive.Data, discarded });
    }

    /// <summary>
    /// failure-advice, rerun-advice: why a <paramref name="command"/> (close or abandon) could not delete the worktree
    /// folder, and that a re-run finishes the job; an abandon re-run is confirmed again with --yes.
    /// </summary>
    internal static string RerunAdvice(string mainRoot, string command, string id) =>
        "A process may be using the folder: a shell standing in it, or a program started in it or holding one of its files open. " +
        $"Leave the folder (or close that program), then from {mainRoot} run sforge {command} {id}{(command == "abandon" ? " --yes" : string.Empty)} " +
        $"again; it finishes the {command}.";

    /// <summary>
    /// Finishes a close that archived the task but could not remove its worktree folder (rerun-record, rerun-order):
    /// the safety check of a first close, then the leftover folder, the worktree admin entries, and the branch, without
    /// writing the archive again. Null when <paramref name="id"/> has no archive of a closed task.
    /// </summary>
    private static Outcome? FinishPartialClose(string mainRoot, string id)
    {
        var config = SforgeConfig.Locate(mainRoot);
        var archive = Path.Combine(TaskArchive.RootFor(config, mainRoot), id);
        var reqPath = Path.Combine(archive, Workshop.ReqFileName);
        var pagePath = Path.Combine(archive, TaskArchive.WorkspaceFile);
        if (!TaskId.TryParse(id, out _) || !File.Exists(reqPath) || !File.Exists(pagePath)
            || ReqFile.Load(pagePath).Get("status") is not ("merged" or "released" or "reported"))
        {
            return null;
        }

        var req = ReqFile.Load(reqPath);
        var branch = req.Branch ?? string.Empty;
        var folder = Path.Combine(mainRoot, config.WorktreeRoot.Replace('/', Path.DirectorySeparatorChar), id);
        var git = new GitRunner(mainRoot);
        var hasBranch = branch.Length > 0 && git.BranchExists(branch);
        var hasFolder = Directory.Exists(folder);
        if (!hasBranch && !hasFolder)
        {
            return Outcome.Ok($"{id} is already closed; its archive is {archive}.", new { id, archive });
        }

        if (hasBranch)
        {
            if (git.HasRemote(config.Remote))
            {
                git.TryRun("fetch", "--quiet", config.Remote);
            }

            var refused = req.Type == TaskType.Study.ToKey()
                ? OwnCommitsRefusal(git, id, branch, req.At)
                : UnmergedRefusal(git, config, id, branch);
            if (refused is not null)
            {
                return refused;
            }
        }

        if (hasFolder)
        {
            if (IsListedWorktree(git, folder))
            {
                return Outcome.Error($"{folder} is still a git worktree, so sforge does not delete it. Run sforge list to see the workshops.",
                    new { id, worktree = folder });
            }

            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Outcome.Error($"Removing the leftover folder {folder} of {id} failed: {exception.Message}\n{RerunAdvice(mainRoot, "close", id)}",
                    new { id, branch, worktree = folder });
            }
        }

        git.TryRun("worktree", "prune");
        if (hasBranch)
        {
            // The safety check above passed, so a forced branch delete loses nothing.
            git.Run("branch", "-D", branch);
        }

        var removed = string.Join(" and ", new[] { hasFolder ? folder : null, hasBranch ? $"the branch {branch}" : null }.OfType<string>());
        return Outcome.Ok($"Finished closing {id}: removed {removed}. Kept the archive {archive}.",
            new { id, branch, worktree = folder, archive });
    }

    /// <summary>Whether git lists <paramref name="folder"/> as one of the repository's worktrees.</summary>
    private static bool IsListedWorktree(GitRunner git, string folder) =>
        git.Run("worktree", "list", "--porcelain").Output.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Any(l => l.StartsWith("worktree ", StringComparison.Ordinal) && RepoLocation.PathsEqual(l["worktree ".Length..], folder));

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
        if (OwnCommitsRefusal(git, workshop.Id, workshop.Branch, ReqFile.Load(task.ReqPath).At) is { } refused)
        {
            return refused;
        }

        return ReportCheck.HasCloseSummary(task)
            ? null
            : Outcome.Error(
                $"{ReportCheck.RelativePath} of {workshop.Id} needs a data-close-summary section with text before the study closes.",
                new { id = workshop.Id });
    }

    /// <summary>Why a study's <paramref name="branch"/> may not be deleted, or null: it has commits beyond its start commit <paramref name="at"/>.</summary>
    private static Outcome? OwnCommitsRefusal(GitRunner git, string id, string branch, string? at)
    {
        if (string.IsNullOrWhiteSpace(at))
        {
            return Outcome.Error($"The req file of the study {id} has no `at:` (its start commit), so its own commits cannot be found.");
        }

        var log = git.TryRun("log", "--format=%h %s", $"{at}..{branch}");
        if (!log.Success)
        {
            return Outcome.Error($"Listing the commits of {branch} since {at} failed: {log.StdErr.Trim()}");
        }

        var own = log.Output.Length == 0 ? [] : log.Output.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        return own.Count == 0
            ? null
            : Outcome.Error(
                $"{branch} has {own.Count} commit(s) of its own beyond its start commit {at}:\n  " + string.Join("\n  ", own) +
                "\nA study keeps no commits of its own: move them to a task branch (or drop them), then close again.",
                new { id, ownCommits = own });
    }

    /// <summary>Why a task's <paramref name="branch"/> may not be deleted, or null: it has commits that are not in the base branch.</summary>
    private static Outcome? UnmergedRefusal(GitRunner git, SforgeConfig config, string id, string branch)
    {
        var lost = UnmergedCommits(git, config, branch);
        return lost.Count == 0
            ? null
            : Outcome.Error(
                $"{branch} has {lost.Count} commit(s) that are not in '{config.BaseBranch}'. Close a task only after its PR is merged.",
                new { id, unmergedCommits = lost });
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
