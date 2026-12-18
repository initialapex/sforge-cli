using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Archive;

/// <summary>
/// One archived task as <c>sforge archive list</c> prints it (cli-archive-output): the front matter of its workspace.md.
/// <see cref="Status"/> is merged, abandoned, released, or reported; empty values are null.
/// </summary>
public sealed record ArchivedTask(
    string Id,
    string Title,
    string Type,
    string Status,
    DateTimeOffset? Started,
    DateTimeOffset? Closed,
    string? Pr,
    string? Reason,
    string? Branch);

/// <summary>
/// <c>sforge archive show</c>: the archived task, its req file in the shape of <c>req show</c>, and its verification
/// results in the shape of <c>verify list</c>, null when the archive holds no verify.json.
/// </summary>
public sealed record ArchivedTaskDetail(ArchivedTask Workspace, ReqView Req, VerifyListView? Verify);

/// <summary><c>sforge archive list | show</c>: reads the archive of the repository, for the app (APP-23).</summary>
public static partial class ArchiveCommands
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [GeneratedRegex(@"^id (\S+)", RegexOptions.Multiline)]
    private static partial Regex MessageIdLine();

    /// <summary>Every archived task of the repository that holds <paramref name="directory"/>, newest closed first.</summary>
    public static Outcome List(string directory)
    {
        if (ArchiveRootOf(directory) is not { } root)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        try
        {
            // archive-list-skips-broken: a folder without workspace.md is an archive whose write failed midway.
            var tasks = Directory.Exists(root)
                ? Directory.EnumerateDirectories(root)
                    .Where(f => File.Exists(Path.Combine(f, TaskArchive.WorkspaceFile)))
                    .Select(f => ReadWorkspace(f))
                    .OrderByDescending(t => t.Closed.HasValue)
                    .ThenByDescending(t => t.Closed)
                    .ThenByDescending(t => t.Id, StringComparer.Ordinal)
                    .ToList()
                : [];
            var message = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{tasks.Count} archived task(s) in {root}."));
            foreach (var task in tasks)
            {
                message.Append(CultureInfo.InvariantCulture,
                    $"\n- {task.Id} ({task.Status}, closed {task.Closed?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?"}): {task.Title}");
            }

            return Outcome.Ok(message.ToString(), tasks);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Outcome.Error($"Cannot read the archive {root}: {exception.Message}");
        }
    }

    /// <summary>One archived task with its req file and verification results; an error when <paramref name="id"/> has none.</summary>
    public static Outcome Show(string directory, string id)
    {
        if (ArchiveRootOf(directory) is not { } root)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        // Only a plain folder name: nothing outside the archive root is read.
        var safe = id.Length > 0 && id is not ("." or "..") && id.IndexOfAny(['/', '\\']) < 0 &&
                   id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        var folder = safe ? Path.Combine(root, id) : null;
        if (folder is null || !File.Exists(Path.Combine(folder, TaskArchive.WorkspaceFile)))
        {
            return Outcome.Error($"No archived task '{id}' in {root} (sforge archive list shows them).");
        }

        try
        {
            var workspace = ReadWorkspace(folder);
            var reqPath = Path.GetFullPath(Path.Combine(folder, Workshop.ReqFileName));
            var reqFile = TaskArchive.ParseReq(File.Exists(reqPath) ? File.ReadAllText(reqPath) : string.Empty);
            var req = ReqShow.Build(reqFile, reqPath, ThreadsOf(folder));
            var verify = ReadVerify(folder, reqFile);
            return Outcome.Ok($"{workspace.Id}: {workspace.Title} ({workspace.Status}), archived in {folder}.",
                new ArchivedTaskDetail(workspace, req, verify));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Outcome.Error($"Cannot read the archived task '{id}' in {folder}: {exception.Message}");
        }
    }

    /// <summary>The archive root of the repository's main checkout, so a task worktree reads it too; null outside a repository.</summary>
    private static string? ArchiveRootOf(string directory) =>
        RepoLocation.Find(directory) is { } location ? TaskArchive.RootFor(SforgeConfig.Locate(location.MainRoot), location.MainRoot) : null;

    /// <summary>The front matter of workspace.md; values TaskArchive wrote as JSON strings are unquoted.</summary>
    private static ArchivedTask ReadWorkspace(string folder)
    {
        var text = File.ReadAllText(Path.Combine(folder, TaskArchive.WorkspaceFile)).Replace("\r\n", "\n");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var end = text.StartsWith("---\n", StringComparison.Ordinal) ? text.IndexOf("\n---\n", 3, StringComparison.Ordinal) : -1;
        foreach (var line in end < 0 ? [] : text[4..end].Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                fields[line[..colon].Trim()] = Unquote(line[(colon + 1)..].Trim());
            }
        }

        string? Value(string key) => fields.TryGetValue(key, out var value) && value.Length > 0 ? value : null;
        DateTimeOffset? Time(string key) =>
            DateTimeOffset.TryParse(Value(key), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

        return new ArchivedTask(Value("task") ?? Path.GetFileName(folder), Value("title") ?? string.Empty, Value("type") ?? string.Empty,
            Value("status") ?? string.Empty, Time("started"), Time("closed"), Value("pr"), Value("reason"), Value("branch"));
    }

    private static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
        {
            return value;
        }

        try
        {
            return JsonSerializer.Deserialize<string>(value) ?? string.Empty;
        }
        catch (JsonException)
        {
            return value;
        }
    }

    /// <summary>The message ids of each archived meeting record, from its <c>id &lt;message id&gt;</c> lines.</summary>
    private static ThreadMessageLookup ThreadsOf(string folder) => thread =>
    {
        var path = Path.Combine(folder, TaskArchive.MeetingsFolder, thread + ".md");
        return Path.GetFileName(path) == thread + ".md" && File.Exists(path)
            ? MessageIdLine().Matches(File.ReadAllText(path).Replace("\r\n", "\n")).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal)
            : null;
    };

    /// <summary>
    /// The archived verification results judged against the HEAD stored at archive time (archive-copy-in-write); null
    /// without a verify.json. Copied evidence is returned as an absolute path inside the archive (evidence-path-form),
    /// any other evidence as written (evidence-not-copied).
    /// </summary>
    private static VerifyListView? ReadVerify(string folder, ReqFile req)
    {
        var path = Path.Combine(folder, VerifyResults.FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path);
        var head = (JsonNode.Parse(text) as JsonObject)?["head"] is JsonValue value && value.TryGetValue<string>(out var h) ? h : string.Empty;
        var results = JsonSerializer.Deserialize<VerifyResults>(text, JsonOptions) ?? new VerifyResults();
        results.Results = results.Results.Select(r => r with { Evidence = Evidence(folder, r.Evidence) }).ToList();
        var cases = VerifyList.Evaluate(req, results, head);
        return new VerifyListView(head, cases, VerifyList.Summarize(cases));
    }

    private static string? Evidence(string folder, string? evidence)
    {
        if (evidence is null || Path.IsPathRooted(evidence) || !evidence.StartsWith(TaskArchive.EvidenceFolder + "/", StringComparison.Ordinal))
        {
            return evidence;
        }

        var full = Path.GetFullPath(Path.Combine(folder, evidence));
        return File.Exists(full) || Directory.Exists(full) ? full : evidence;
    }
}
