using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Archive;

/// <summary>How a task ended, the <c>status</c> of its archive.</summary>
public enum ArchiveStatus
{
    Merged,
    Abandoned,
    Released,
    Reported,
}

/// <summary>The merged pull request URL of <paramref name="branch"/>, or null when there is none or the lookup fails.</summary>
public delegate string? PullRequestUrlLookup(string mainRoot, string branch);

/// <summary>
/// The archive of a task (ROLE-06 to ROLE-09): <c>&lt;archive root&gt;/&lt;task id&gt;/</c> with workspace.md, req.md,
/// one meeting record per thread, and the scratch files the threads refer to. Written before the worktree goes
/// (archive-first), mechanically, without Claude (archive-format).
/// </summary>
public static partial class TaskArchive
{
    public const string WorkspaceFile = "workspace.md";
    public const string MeetingsFolder = "meetings";
    public const string ScratchFolder = "scratch";
    public const string EvidenceFolder = "evidence";

    private const string ScratchPrefix = ".sforge/scratch/";

    /// <summary>archive-root: the archive root of the repository whose main checkout is <paramref name="mainRoot"/>.</summary>
    public static string RootFor(SforgeConfig config, string mainRoot)
    {
        if (string.IsNullOrWhiteSpace(config.ArchiveRoot))
        {
            return Path.Combine(mainRoot, Workshop.LocalFolderName, "archive");
        }

        var expanded = Environment.ExpandEnvironmentVariables(config.ArchiveRoot.Trim());
        return Path.GetFullPath(Path.IsPathRooted(expanded) ? expanded : Path.Combine(mainRoot, expanded));
    }

    /// <summary>The pull request of a closing task: the lookup's answer, or null when it has none or fails (archive-pr).</summary>
    public static string? PullRequestOf(PullRequestUrlLookup? lookup, string mainRoot, string branch)
    {
        if (lookup is null)
        {
            return null;
        }

        try
        {
            var url = lookup(mainRoot, branch);
            return string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Best effort: a missing link never blocks a close.
            return null;
        }
    }

    /// <summary>Writes the archive of <paramref name="workshop"/>; an error outcome when it cannot (archive-first).</summary>
    public static Outcome Write(string mainRoot, SforgeConfig config, WorkshopInfo workshop, ArchiveStatus status,
        string? reason, string? pullRequest, DateTimeOffset now)
    {
        var folder = Path.Combine(RootFor(config, mainRoot), workshop.Id);
        try
        {
            if (Directory.Exists(folder))
            {
                // A repeated close after a failure replaces the earlier archive.
                Directory.Delete(folder, recursive: true);
            }

            Directory.CreateDirectory(folder);
            var task = new Workshop(workshop.Path);
            var req = File.Exists(task.ReqPath) ? File.ReadAllText(task.ReqPath) : string.Empty;
            File.WriteAllText(Path.Combine(folder, Workshop.ReqFileName), req);

            // report-archive: a study's report is its result and is never committed.
            var report = ReportCheck.PathOf(task);
            if (File.Exists(report))
            {
                File.Copy(report, Path.Combine(folder, ReportCheck.FileName), overwrite: true);
            }

            CopyVerification(folder, task);

            var repo = Path.GetFileName(mainRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var reqFile = ParseReq(req);
            var threads = LoadThreads(task);
            var decisions = Decisions(reqFile, threads);
            var meetings = WriteMeetings(folder, task, workshop.Id, repo, pullRequest, threads, decisions);
            File.WriteAllText(Path.Combine(folder, WorkspaceFile),
                WorkspacePage(workshop, repo, status, reason, pullRequest, now, reqFile, meetings, decisions));
            return Outcome.Ok($"Archived {workshop.Id} in {folder}.", new { folder, meetings = meetings.Count });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Outcome.Error($"Could not write the archive {folder}: {exception.Message} Nothing was deleted; " +
                "fix the folder (or archiveRoot in .sforge.json) and run the command again.");
        }
    }

    /// <summary>
    /// archived-evidence: copies the worktree's verify.json with the worktree HEAD as <c>head</c>, and the evidence it
    /// names inside the worktree, rewritten to archive-relative paths (archive-copy-in-write). Other evidence keeps its
    /// text (evidence-not-copied).
    /// </summary>
    private static void CopyVerification(string folder, Workshop task)
    {
        var path = VerifyResults.PathFor(task);
        if (!File.Exists(path))
        {
            return;
        }

        var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                   ?? throw new JsonException($"{path} does not hold a JSON object.");
        json["head"] = Head(task.WorktreePath);
        var archived = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var result in (json["results"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (result["evidence"] is not JsonValue value || !value.TryGetValue<string>(out var evidence))
            {
                continue;
            }

            if (!archived.TryGetValue(evidence, out var relative))
            {
                relative = CopyEvidence(folder, task.WorktreePath, evidence);
                archived[evidence] = relative;
            }

            if (relative is not null)
            {
                result["evidence"] = relative;
            }
        }

        File.WriteAllText(Path.Combine(folder, VerifyResults.FileName), json.ToJsonString(Indented) + "\n");
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>The HEAD of the worktree, or null when git cannot tell.</summary>
    private static string? Head(string worktree)
    {
        try
        {
            var result = new GitRunner(worktree).TryRun("rev-parse", "HEAD");
            return result.Success && result.Output.Length > 0 ? result.Output : null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies the file or folder that <paramref name="evidence"/> names inside the worktree to the archive's evidence
    /// folder: <c>.sforge/evidence/&lt;rest&gt;</c> to <c>evidence/&lt;rest&gt;</c>, any other path to
    /// <c>evidence/&lt;path&gt;</c>. Returns the archive-relative path, or null when nothing was copied.
    /// </summary>
    private static string? CopyEvidence(string folder, string worktree, string evidence)
    {
        var top = Path.GetFullPath(worktree).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string source;
        try
        {
            source = Path.GetFullPath(Path.IsPathRooted(evidence) ? evidence : Path.Combine(top, evidence));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!source.StartsWith(top, StringComparison.OrdinalIgnoreCase) || !(File.Exists(source) || Directory.Exists(source)))
        {
            return null;
        }

        const string evidencePrefix = ".sforge/evidence/";
        var relative = Path.GetRelativePath(top, source).Replace('\\', '/');
        var rest = relative.StartsWith(evidencePrefix, StringComparison.OrdinalIgnoreCase) && relative.Length > evidencePrefix.Length
            ? relative[evidencePrefix.Length..]
            : relative;
        var target = Path.Combine(folder, EvidenceFolder, rest);
        if (File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
            return EvidenceFolder + "/" + rest;
        }

        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy, overwrite: true);
        }

        return EvidenceFolder + "/" + rest;
    }

    private sealed record MeetingRow(ThreadInfo Info, int Messages);

    private sealed record ArchivedThread(ThreadInfo Info, IReadOnlyList<ThreadMessage> Messages);

    /// <summary>A req decision and its source; the source links only when <c>Problem</c> is null.</summary>
    private sealed record SourcedDecision(ReqEntry Entry, ReqSource? Source);

    /// <summary>
    /// The req file. A frontmatter that is not closed makes the whole text the body, so its sections still reach the
    /// archive, which must be written anyway.
    /// </summary>
    internal static ReqFile ParseReq(string req)
    {
        try
        {
            return ReqFile.Parse(req);
        }
        catch (InvalidDataException)
        {
            return ReqFile.Parse("\n" + req);
        }
    }

    /// <summary>Every thread of the workshop with its messages, oldest first.</summary>
    private static List<ArchivedThread> LoadThreads(Workshop task)
    {
        if (!Directory.Exists(Path.Combine(task.LocalFolder, ThreadStore.FolderName)))
        {
            return [];
        }

        var (store, _) = ThreadStore.Find(task.WorktreePath);
        return store is null
            ? []
            : store.LoadAll().OrderBy(i => i.Created).Select(i => new ArchivedThread(i, store.Messages(i.Id))).ToList();
    }

    /// <summary>The Decisions of the req file with their sources checked against the archived threads (archive-sources).</summary>
    private static List<SourcedDecision> Decisions(ReqFile req, IReadOnlyList<ArchivedThread> threads)
    {
        var ids = threads.ToDictionary(t => t.Info.Id, t => (IReadOnlySet<string>)t.Messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        ThreadMessageLookup lookup = thread => ids.GetValueOrDefault(thread);
        return (ReqDocument.Section(req.Body, "Decisions")?.Entries ?? [])
            .Select(e => new SourcedDecision(e, ReqSources.Of(e, lookup)))
            .ToList();
    }

    private static List<MeetingRow> WriteMeetings(string folder, Workshop task, string taskId, string repo, string? pullRequest,
        IReadOnlyList<ArchivedThread> threads, IReadOnlyList<SourcedDecision> decisions)
    {
        var rows = new List<MeetingRow>();
        foreach (var (info, messages) in threads)
        {
            var copied = CopyScratch(folder, task, messages);
            var fromThread = decisions.Where(d => d.Source is { Problem: null } s && s.Thread == info.Id).ToList();
            Directory.CreateDirectory(Path.Combine(folder, MeetingsFolder));
            File.WriteAllText(Path.Combine(folder, MeetingsFolder, info.Id + ".md"),
                MeetingRecord(info, messages, taskId, repo, pullRequest, copied, fromThread));
            rows.Add(new MeetingRow(info, messages.Count));
        }

        return rows;
    }

    /// <summary>archive-attachments: copies the scratch files that messages refer to; returns the refs copied.</summary>
    private static HashSet<string> CopyScratch(string folder, Workshop task, IReadOnlyList<ThreadMessage> messages)
    {
        var copied = new HashSet<string>(StringComparer.Ordinal);
        var scratch = Path.GetFullPath(Path.Combine(task.LocalFolder, "scratch")) + Path.DirectorySeparatorChar;
        foreach (var reference in messages.SelectMany(m => m.Refs).Distinct(StringComparer.Ordinal))
        {
            var relative = ScratchRelative(reference);
            if (relative is null)
            {
                continue;
            }

            var source = Path.GetFullPath(Path.Combine(scratch, relative));
            if (!source.StartsWith(scratch, StringComparison.OrdinalIgnoreCase) || !File.Exists(source))
            {
                continue;
            }

            var target = Path.Combine(folder, ScratchFolder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
            copied.Add(reference);
        }

        return copied;
    }

    /// <summary>The path under .sforge/scratch/ that <paramref name="reference"/> names, or null.</summary>
    private static string? ScratchRelative(string reference)
    {
        var normalized = reference.Trim().Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.StartsWith(ScratchPrefix, StringComparison.OrdinalIgnoreCase) && normalized.Length > ScratchPrefix.Length
            ? normalized[ScratchPrefix.Length..]
            : null;
    }

    private static string MeetingRecord(ThreadInfo info, IReadOnlyList<ThreadMessage> messages, string taskId, string repo,
        string? pullRequest, HashSet<string> copied, IReadOnlyList<SourcedDecision> decisions)
    {
        var text = new StringBuilder();
        text.Append("---\n");
        Field(text, "topic", info.Topic);
        Field(text, "task", taskId);
        Field(text, "repo", repo);
        Field(text, "thread", info.Id);
        Field(text, "state", info.State);
        Field(text, "started", Time(info.Created));
        Field(text, "ended", info.Closed is { } closed ? Time(closed) : messages.Count > 0 ? Time(messages[^1].At) : string.Empty);
        text.Append("participants: [").Append(string.Join(", ", info.Participants)).Append("]\n");
        Field(text, "outcome", info.Outcome ?? string.Empty);
        Field(text, "messages", messages.Count.ToString(CultureInfo.InvariantCulture));
        // Background role sessions report no cost: an unknown cost stays empty rather than 0.
        Field(text, "cost", info.Costs.Count == 0 ? string.Empty : info.Costs.Values.Sum().ToString("0.####", CultureInfo.InvariantCulture));
        Field(text, "pr", pullRequest ?? string.Empty);
        text.Append("---\n\n");

        text.Append("# Meeting record: ").Append(info.Topic).Append("\n\n");
        text.Append("## Outcome\n\n")
            .Append(string.IsNullOrWhiteSpace(info.Outcome) ? $"The thread is {info.State}; no outcome was recorded." : info.Outcome)
            .Append("\n\n");

        text.Append("## Decision requests\n\n");
        var requests = messages.Where(m => m.Kind == MessageKinds.DecisionRequest).ToList();
        if (requests.Count == 0)
        {
            text.Append("None.\n");
        }

        foreach (var request in requests)
        {
            text.Append("- ").Append(Short(request.At)).Append(' ').Append(request.From).Append(": ").Append(OneLine(request.Body)).Append('\n');
            foreach (var reply in messages.Where(m => m.ReplyTo == request.Id))
            {
                text.Append("  - ").Append(Short(reply.At)).Append(' ').Append(Speaker(reply)).Append(": ").Append(OneLine(reply.Body)).Append('\n');
            }

            foreach (var decision in decisions.Where(d => d.Source!.Message == request.Id))
            {
                text.Append("  - → decision ").Append(DecisionText(decision.Entry)).Append('\n');
            }
        }

        text.Append("\n## Decisions\n\n");
        if (decisions.Count == 0)
        {
            text.Append("None came from this thread.\n");
        }

        foreach (var decision in decisions)
        {
            var source = messages.First(m => m.Id == decision.Source!.Message);
            text.Append("- ").Append(DecisionText(decision.Entry))
                .Append(" (by ").Append(decision.Entry.Field("by") ?? "developer")
                .Append("; from ").Append(Short(source.At)).Append(' ').Append(source.From).Append(", id ").Append(source.Id).Append(")\n");
        }

        text.Append("\n## Discussion\n");
        foreach (var message in messages)
        {
            text.Append("\n### ").Append(Short(message.At)).Append(' ').Append(message.From).Append(" → ")
                .Append(string.Join(", ", message.To)).Append(" · ").Append(message.Kind).Append('\n');
            text.Append("\nid ").Append(message.Id);
            if (message.ReplyTo is not null)
            {
                text.Append(" · reply to ").Append(message.ReplyTo);
            }

            if (message.RelayedFrom is not null)
            {
                text.Append(" · relayed from ").Append(message.RelayedFrom);
            }

            text.Append('\n');
            if (message.Refs.Count > 0)
            {
                text.Append("\nRefs: ").Append(string.Join(", ", message.Refs.Select(r => Reference(r, copied)))).Append('\n');
            }

            text.Append('\n').Append(message.Body.Replace("\r\n", "\n").TrimEnd()).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Who decided: the developer whose words the lead relayed, or the poster.</summary>
    private static string Speaker(ThreadMessage message) =>
        message.RelayedFrom is { } source ? $"{source} (via {message.From})" : message.From;

    private static string Reference(string reference, HashSet<string> copied) =>
        copied.Contains(reference) && ScratchRelative(reference) is { } relative
            ? $"[{reference}](../{ScratchFolder}/{relative})"
            : $"`{reference}`";

    private static string WorkspacePage(WorkshopInfo workshop, string repo, ArchiveStatus status, string? reason, string? pullRequest,
        DateTimeOffset now, ReqFile req, IReadOnlyList<MeetingRow> meetings, IReadOnlyList<SourcedDecision> decisions)
    {
        var text = new StringBuilder();
        text.Append("---\n");
        Field(text, "task", workshop.Id);
        Field(text, "title", workshop.Title);
        Field(text, "type", workshop.Type);
        Field(text, "repo", repo);
        Field(text, "branch", workshop.Branch);
        Field(text, "status", status.ToString().ToLowerInvariant());
        Field(text, "started", req.Get("created") ?? string.Empty);
        Field(text, "closed", Time(now));
        Field(text, "pr", pullRequest ?? string.Empty);
        Field(text, "reason", reason?.Trim() ?? string.Empty);
        text.Append("---\n\n");

        text.Append("# ").Append(workshop.Title).Append(" (").Append(workshop.Id).Append(")\n\n");
        var goal = ReqDocument.Section(req.Body, "Goal")?.Content ?? string.Empty;
        text.Append("## Goal\n\n").Append(goal.Length > 0 ? goal : "(none written)").Append("\n\n");
        text.Append("## Decisions\n\n");
        if (decisions.Count == 0)
        {
            text.Append("None.\n\n");
        }
        else
        {
            text.Append("| Decision | By | Source |\n|---|---|---|\n");
            foreach (var decision in decisions)
            {
                text.Append("| ").Append(Cell(DecisionText(decision.Entry)))
                    .Append(" | ").Append(Cell(decision.Entry.Field("by") ?? "developer"))
                    .Append(" | ").Append(SourceCell(decision.Source, meetings)).Append(" |\n");
            }

            text.Append('\n');
        }

        text.Append("## Meeting records\n\n");
        if (meetings.Count == 0)
        {
            text.Append("None.\n");
            return text.ToString();
        }

        text.Append("| Time | Topic | Participants | Messages | Outcome |\n|---|---|---|---|---|\n");
        foreach (var row in meetings)
        {
            text.Append("| ").Append(Short(row.Info.Created))
                .Append(" | [").Append(Cell(row.Info.Topic)).Append("](").Append(MeetingsFolder).Append('/').Append(row.Info.Id).Append(".md)")
                .Append(" | ").Append(string.Join(", ", row.Info.Participants))
                .Append(" | ").Append(row.Messages.ToString(CultureInfo.InvariantCulture))
                .Append(" | ").Append(Cell(row.Info.Outcome ?? $"({row.Info.State})")).Append(" |\n");
        }

        return text.ToString();
    }

    /// <summary>A front matter line; values YAML would misread are written as JSON strings (valid YAML).</summary>
    private static void Field(StringBuilder text, string name, string value)
    {
        var line = OneLine(value);
        var plain = line.Length == 0 || !NeedsQuotes().IsMatch(line);
        text.Append(name).Append(": ").Append(plain ? line : JsonSerializer.Serialize(line)).Append('\n');
    }

    [GeneratedRegex("^[\\[\\]{}&*!|>'\"%@`#,?:-]|: | #|:$")]
    private static partial Regex NeedsQuotes();

    /// <summary><c>`slug`: decision text</c>.</summary>
    private static string DecisionText(ReqEntry decision) =>
        $"`{decision.Name}`: {OneLine(decision.Field("decision") ?? string.Empty)}";

    /// <summary>The source of a decision: a link to its meeting record, its text when it is broken, or a dash.</summary>
    private static string SourceCell(ReqSource? source, IReadOnlyList<MeetingRow> meetings)
    {
        if (source is null)
        {
            return "—";
        }

        var meeting = source.Problem is null ? meetings.FirstOrDefault(m => m.Info.Id == source.Thread) : null;
        return meeting is null
            ? $"`{source.Text.Replace("|", "\\|")}`"
            : $"[{Cell(meeting.Info.Topic)}]({MeetingsFolder}/{meeting.Info.Id}.md) · {source.Message}";
    }

    private static string Time(DateTimeOffset at) => at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string Short(DateTimeOffset at) => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string OneLine(string text) => text.Replace("\r\n", " ").Replace('\n', ' ').Trim();

    private static string Cell(string text) => OneLine(text).Replace("|", "\\|");
}
