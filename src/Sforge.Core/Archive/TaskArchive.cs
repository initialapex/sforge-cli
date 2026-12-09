using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

namespace Sforge.Core.Archive;

/// <summary>How a task ended, the <c>status</c> of its archive.</summary>
public enum ArchiveStatus
{
    Merged,
    Abandoned,
    Released,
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

            var repo = Path.GetFileName(mainRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var meetings = WriteMeetings(folder, task, workshop.Id, repo, pullRequest);
            File.WriteAllText(Path.Combine(folder, WorkspaceFile),
                WorkspacePage(workshop, repo, status, reason, pullRequest, now, req, meetings));
            return Outcome.Ok($"Archived {workshop.Id} in {folder}.", new { folder, meetings = meetings.Count });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Outcome.Error($"Could not write the archive {folder}: {exception.Message} Nothing was deleted; " +
                "fix the folder (or archiveRoot in .sforge.json) and run the command again.");
        }
    }

    private sealed record MeetingRow(ThreadInfo Info, int Messages);

    private static List<MeetingRow> WriteMeetings(string folder, Workshop task, string taskId, string repo, string? pullRequest)
    {
        var rows = new List<MeetingRow>();
        if (!Directory.Exists(Path.Combine(task.LocalFolder, ThreadStore.FolderName)))
        {
            return rows;
        }

        var (store, _) = ThreadStore.Find(task.WorktreePath);
        if (store is null)
        {
            return rows;
        }

        foreach (var info in store.LoadAll().OrderBy(i => i.Created))
        {
            var messages = store.Messages(info.Id);
            var copied = CopyScratch(folder, task, messages);
            Directory.CreateDirectory(Path.Combine(folder, MeetingsFolder));
            File.WriteAllText(Path.Combine(folder, MeetingsFolder, info.Id + ".md"),
                MeetingRecord(info, messages, taskId, repo, pullRequest, copied));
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
        string? pullRequest, HashSet<string> copied)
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
        DateTimeOffset now, string req, IReadOnlyList<MeetingRow> meetings)
    {
        var text = new StringBuilder();
        text.Append("---\n");
        Field(text, "task", workshop.Id);
        Field(text, "title", workshop.Title);
        Field(text, "type", workshop.Type);
        Field(text, "repo", repo);
        Field(text, "branch", workshop.Branch);
        Field(text, "status", status.ToString().ToLowerInvariant());
        Field(text, "started", FrontMatterValue(req, "created") ?? string.Empty);
        Field(text, "closed", Time(now));
        Field(text, "pr", pullRequest ?? string.Empty);
        Field(text, "reason", reason?.Trim() ?? string.Empty);
        text.Append("---\n\n");

        text.Append("# ").Append(workshop.Title).Append(" (").Append(workshop.Id).Append(")\n\n");
        var goal = Section(req, "Goal");
        text.Append("## Goal\n\n").Append(goal.Length > 0 ? goal : "(none written)").Append("\n\n");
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

    private static string? FrontMatterValue(string req, string name)
    {
        var match = Regex.Match(req.Replace("\r\n", "\n"), $"\\A---\\n(?:.*\\n)*?{Regex.Escape(name)}:[ \\t]*(.*)\\n");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    /// <summary>The text of a <c>## name</c> section of the req file, without HTML comments.</summary>
    private static string Section(string req, string name)
    {
        var match = Regex.Match(req.Replace("\r\n", "\n"), $"^## {Regex.Escape(name)}\\n(.*?)(?=^## |\\z)",
            RegexOptions.Multiline | RegexOptions.Singleline);
        return match.Success
            ? Regex.Replace(match.Groups[1].Value, "<!--.*?-->", string.Empty, RegexOptions.Singleline).Trim()
            : string.Empty;
    }

    private static string Time(DateTimeOffset at) => at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string Short(DateTimeOffset at) => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string OneLine(string text) => text.Replace("\r\n", " ").Replace('\n', ' ').Trim();

    private static string Cell(string text) => OneLine(text).Replace("|", "\\|");
}
