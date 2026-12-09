using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Lessons;

/// <summary>One correction event (T6): what went wrong, where, and how it was found.</summary>
public sealed record Lesson(
    string Id,
    DateTimeOffset Time,
    string Repo,
    string? Task,
    string Source,
    string Kind,
    string Scope,
    string What,
    string? Where,
    string? Fix);

/// <summary>The events of one kind, for <c>sforge lessons list</c>.</summary>
public sealed record LessonGroup(
    string Kind,
    string Scope,
    int Count,
    bool Repeated,
    DateTimeOffset Last,
    IReadOnlyList<string> Ids);

/// <summary>The fields of <c>sforge lessons add</c>.</summary>
public sealed record LessonInput(string? Kind, string? Scope, string? What, string? Where, string? Fix);

/// <summary>
/// The local lessons store: one JSON-lines file per repository in <c>%USERPROFILE%\.sforge\lessons</c>,
/// never committed (T6-2).
/// </summary>
public static class LessonStore
{
    public const string RootVariable = "SFORGE_LESSONS_DIR";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The store folder (<see cref="RootFor"/>). The default one takes over the lessons of the old stores the first
    /// time (<see cref="MigrateLegacy"/>).
    /// </summary>
    public static string DefaultRoot()
    {
        var overridden = Environment.GetEnvironmentVariable(RootVariable);
        var root = RootFor(overridden, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (string.IsNullOrWhiteSpace(overridden))
        {
            MigrateLegacy(root, LegacyRoots(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
        }

        return root;
    }

    /// <summary>
    /// <c>SFORGE_LESSONS_DIR</c> when set, else <c>%USERPROFILE%\.sforge\lessons</c> (user-root): the Claude desktop
    /// app's MSIX package virtualizes writes under AppData, so a store there splits between the app and a terminal.
    /// </summary>
    public static string RootFor(string? overridden, string userProfile) =>
        string.IsNullOrWhiteSpace(overridden) ? Path.Combine(userProfile, ".sforge", "lessons") : overridden;

    /// <summary>
    /// The stores of earlier versions: <c>%LOCALAPPDATA%\sforge\lessons</c>, and its copy in every package's
    /// <c>LocalCache</c>, where a packaged app's writes landed.
    /// </summary>
    public static IReadOnlyList<string> LegacyRoots(string localAppData)
    {
        var roots = new List<string> { Path.Combine(localAppData, "sforge", "lessons") };
        var packages = Path.Combine(localAppData, "Packages");
        if (Directory.Exists(packages))
        {
            roots.AddRange(Directory.EnumerateDirectories(packages)
                .Select(p => Path.Combine(p, "LocalCache", "Local", "sforge", "lessons"))
                .Where(Directory.Exists)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        }

        return roots;
    }

    /// <summary>
    /// migrate-legacy: while <paramref name="root"/> holds no store file, copies every repository file of
    /// <paramref name="legacyRoots"/> into it, each lesson once by id, ordered by time; the old files stay. An I/O
    /// error skips the copy (migrate-safely): a lesson is never worth failing the developer's command.
    /// </summary>
    public static void MigrateLegacy(string root, IEnumerable<string> legacyRoots)
    {
        try
        {
            if (Directory.Exists(root) && Directory.EnumerateFiles(root, "*.jsonl").Any())
            {
                return;
            }

            var files = legacyRoots
                .Where(Directory.Exists)
                .SelectMany(r => Directory.EnumerateFiles(r, "*.jsonl"))
                .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                return;
            }

            Directory.CreateDirectory(root);
            foreach (var group in files)
            {
                var lessons = group.SelectMany(Load)
                    .GroupBy(l => l.Id, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .OrderBy(l => l.Time)
                    .ToList();
                File.WriteAllLines(Path.Combine(root, group.Key!), lessons.Select(l => JsonSerializer.Serialize(l, JsonOptions)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The old stores stay where they are; the next command tries again while the new root is empty.
        }
    }

    /// <summary>The main checkout's folder name and 8 hex digits of its full path, shared by every worktree.</summary>
    public static string RepoKey(string mainRoot)
    {
        var full = Normalize(mainRoot);
        var name = string.Concat(Path.GetFileName(full).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())));
        return $"{name}-{hash[..8]}";
    }

    public static string FileFor(string root, string mainRoot) => Path.Combine(root, RepoKey(mainRoot) + ".jsonl");

    /// <summary>The events of one store file; a missing file is empty and an unreadable line is skipped.</summary>
    public static IReadOnlyList<Lesson> Load(string file)
    {
        if (!File.Exists(file))
        {
            return [];
        }

        var lessons = new List<Lesson>();
        foreach (var line in File.ReadAllLines(file))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<Lesson>(line, JsonOptions) is { } lesson)
                {
                    lessons.Add(lesson);
                }
            }
            catch (JsonException)
            {
                // A line edited by hand into something else must not hide the other events.
            }
        }

        return lessons;
    }

    /// <summary>Every event of every repository on this machine.</summary>
    public static IReadOnlyList<Lesson> LoadAll(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*.jsonl").OrderBy(f => f, StringComparer.Ordinal).SelectMany(Load).ToList()
            : [];

    public static void Append(string root, Lesson lesson)
    {
        Directory.CreateDirectory(root);
        File.AppendAllText(FileFor(root, lesson.Repo), JsonSerializer.Serialize(lesson, JsonOptions) + "\n");
    }

    internal static string Normalize(string path) => Path.GetFullPath(path).TrimEnd('\\', '/');
}

/// <summary><c>sforge lessons add | list | export</c>, and the events the CLI records by itself (T6-5).</summary>
public static partial class LessonCommands
{
    public const string AddUsage =
        "Usage: sforge lessons add --kind <slug> --scope <project|sforge> --what \"...\" [--where \"...\"] [--fix \"...\"]";

    public static IReadOnlyList<string> Scopes { get; } = ["project", "sforge"];

    // sforge's own repositories may be named in a lesson about sforge.
    private static readonly HashSet<string> OwnNames = new(["sforge", "sforge-cli"], StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex Slug();

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NotSlug();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]|\\\\[^\s\\]+\\|(?<![\w.~])/[\w.-]+/|\b[A-Za-z][A-Za-z0-9+.-]*://|\bgit@[\w.-]+:")]
    private static partial Regex PathOrUrl();

    /// <summary><c>sforge lessons add</c>: an event the agent records, for example a developer's correction.</summary>
    public static Outcome Add(string directory, string root, LessonInput input, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(input.Kind) || string.IsNullOrWhiteSpace(input.Scope) || string.IsNullOrWhiteSpace(input.What))
        {
            return Outcome.Error(AddUsage);
        }

        if (!Slug().IsMatch(input.Kind))
        {
            var suggestion = NotSlug().Replace(input.Kind.ToLowerInvariant(), "-").Trim('-');
            return Outcome.Error($"The kind '{input.Kind}' is not a slug: use lowercase words joined by dashes, such as '{suggestion}'.");
        }

        if (!Scopes.Contains(input.Scope))
        {
            return Outcome.Error($"The scope is project or sforge, not '{input.Scope}'.");
        }

        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var mainRoot = LessonStore.Normalize(location.MainRoot);
        if (input.Scope == "sforge")
        {
            var names = RepositoryNames(LessonStore.LoadAll(root).Select(l => l.Repo).Append(mainRoot));
            var found = new[] { input.What, input.Where, input.Fix }.SelectMany(t => ProjectDetails(t, names)).Distinct().ToList();
            if (found.Count > 0)
            {
                return Outcome.Error(
                    "Write a lesson about sforge without project details (absolute paths, URLs, repository names); it is exported "
                    + $"to carry out of this machine. Found: {string.Join(", ", found)}.");
            }
        }

        var lesson = new Lesson(NewId(), now, mainRoot, TaskOf(location), "developer", input.Kind, input.Scope,
            input.What.Trim(), Trimmed(input.Where), Trimmed(input.Fix));
        LessonStore.Append(root, lesson);
        return Outcome.Ok($"Recorded {lesson.Kind} ({lesson.Scope}) as {lesson.Id}.", lesson);
    }

    /// <summary><c>sforge lessons list</c>: this repository's events by kind; two of one kind make it repeated.</summary>
    public static Outcome List(string directory, string root, string? task)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var events = LessonStore.Load(LessonStore.FileFor(root, location.MainRoot))
            .Where(l => task is null || string.Equals(l.Task, task, StringComparison.Ordinal))
            .ToList();
        if (events.Count == 0)
        {
            return Outcome.Ok(task is null ? "No lessons recorded for this repository." : $"No lessons recorded for {task}.",
                Array.Empty<LessonGroup>());
        }

        IReadOnlyList<LessonGroup> groups = events
            .GroupBy(l => l.Kind, StringComparer.Ordinal)
            .Select(g =>
            {
                var ordered = g.OrderBy(l => l.Time).ToList();
                return new LessonGroup(g.Key, ordered[^1].Scope, ordered.Count, ordered.Count >= 2, ordered[^1].Time,
                    ordered.Select(l => l.Id).ToList());
            })
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Kind, StringComparer.Ordinal)
            .ToList();
        var lines = groups.Select(g =>
            $"{g.Kind,-28} {g.Scope,-8} {g.Count,3} event(s), last {Day(g.Last)}{(g.Repeated ? "  repeated" : string.Empty)}  [{string.Join(" ", g.Ids)}]");
        var message = string.Join("\n", lines)
            + $"\nKinds in use (reuse one when it fits): {string.Join(", ", groups.Select(g => g.Kind).Order(StringComparer.Ordinal))}";
        return Outcome.Ok(message, groups);
    }

    /// <summary>
    /// <c>sforge lessons export --to &lt;folder&gt;</c>: the lessons about sforge itself from every repository on
    /// this machine, as one Markdown file without project details (T6-6).
    /// </summary>
    public static Outcome Export(string root, string folder, bool dryRun, DateTimeOffset now)
    {
        var all = LessonStore.LoadAll(root);
        var events = all.Where(l => l.Scope == "sforge").ToList();
        if (events.Count == 0)
        {
            return Outcome.Ok("Nothing to export: no lessons about sforge are recorded on this machine.");
        }

        var names = RepositoryNames(all.Select(l => l.Repo));
        var offenders = events
            .Select(l => (l.Id, Found: new[] { l.What, l.Where, l.Fix }.SelectMany(t => ProjectDetails(t, names)).Distinct().ToList()))
            .Where(o => o.Found.Count > 0)
            .ToList();
        if (offenders.Count > 0)
        {
            return Outcome.Error(
                $"These lessons about sforge name project details; edit or remove them in {root} before exporting: "
                + string.Join("; ", offenders.Select(o => $"{o.Id} ({string.Join(", ", o.Found)})")),
                new { offenders = offenders.Select(o => o.Id).ToList() });
        }

        var markdown = ExportMarkdown(events, now);
        if (dryRun)
        {
            return Outcome.Ok(markdown);
        }

        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"sforge-lessons-{Day(now)}.md");
        File.WriteAllText(path, markdown);
        var kinds = events.Select(l => l.Kind).Distinct(StringComparer.Ordinal).Count();
        return Outcome.Ok($"Wrote {path}: {kinds} kind(s), {events.Count} event(s).", new { path, kinds, events = events.Count });
    }

    /// <summary>A failed or inconclusive verification of a case (T6-5); never fails the caller.</summary>
    public static void RecordVerification(string worktree, string caseId, string result, string? note, DateTimeOffset now,
        string? root = null)
    {
        var kind = result switch
        {
            "FAIL" => "verify-fail",
            "INCONCLUSIVE" => "verify-inconclusive",
            _ => null,
        };
        if (kind is not null)
        {
            RecordQuietly(worktree, root, "verify", kind, string.IsNullOrWhiteSpace(note) ? "no note" : note.Trim(), caseId, now);
        }
    }

    /// <summary>
    /// The <c>Sforge-Unlock</c> trailers of a commit the lock check accepted (T6-5), as one event: one agreement,
    /// however many items it unlocks. Never fails the hook.
    /// </summary>
    public static void RecordUnlocks(string directory, string message, DateTimeOffset now, string? root = null)
    {
        var unlocks = Locking.LockService.UnlocksWithReasons(message).ToList();
        if (unlocks.Count == 0)
        {
            return;
        }

        var items = string.Join(", ", unlocks.Select(u => u.Item));
        var reasons = string.Join("; ", unlocks.Select(u => u.Reason).Distinct(StringComparer.Ordinal));
        RecordQuietly(directory, root, "unlock", "locked-test-changed", reasons, items, now);
    }

    private static void RecordQuietly(string directory, string? root, string source, string kind, string what, string where,
        DateTimeOffset now)
    {
        try
        {
            var location = RepoLocation.Find(directory);
            if (location is null)
            {
                return;
            }

            var store = root ?? LessonStore.DefaultRoot();
            var mainRoot = LessonStore.Normalize(location.MainRoot);
            var task = TaskOf(location);

            // The commit-msg hook runs again on an amend: the same event of the same task is kept once.
            var known = LessonStore.Load(LessonStore.FileFor(store, mainRoot));
            if (known.Any(l => l.Task == task && l.Kind == kind && l.Where == where && l.What == what))
            {
                return;
            }

            LessonStore.Append(store, new Lesson(NewId(), now, mainRoot, task, source, kind, "project", what, where, null));
        }
        catch (Exception)
        {
            // Recording is best effort: a verification or a commit never fails because of it.
        }
    }

    private static string ExportMarkdown(IReadOnlyList<Lesson> events, DateTimeOffset now)
    {
        var text = new StringBuilder();
        text.Append("# sforge lessons\n\n")
            .Append($"Exported {Day(now)}. Lessons about sforge itself, recorded with `sforge lessons add --scope sforge`;\n")
            .Append("no project names, paths, or code. Read them in the sforge repository with `/sforge:lessons import`.\n");
        foreach (var group in events.GroupBy(l => l.Kind, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(l => l.Time).ToList();
            text.Append($"\n## {group.Key}\n\n")
                .Append($"- events: {ordered.Count} ({Day(ordered[0].Time)} to {Day(ordered[^1].Time)})\n");
            AppendList(text, "what", ordered.Select(l => l.What));
            AppendList(text, "where", ordered.Select(l => l.Where));
            AppendList(text, "fix", ordered.Select(l => l.Fix));
        }

        return text.ToString();
    }

    private static void AppendList(StringBuilder text, string label, IEnumerable<string?> values)
    {
        var distinct = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
        {
            return;
        }

        text.Append($"- {label}:\n");
        foreach (var value in distinct)
        {
            text.Append($"  - {value.ReplaceLineEndings(" ")}\n");
        }
    }

    /// <summary>The folder names of repositories that must not appear in a lesson about sforge.</summary>
    private static IReadOnlyList<string> RepositoryNames(IEnumerable<string> repos) =>
        repos.Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.GetFileName(r.TrimEnd('\\', '/')))
            .Where(n => n.Length >= 3 && !OwnNames.Contains(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static IEnumerable<string> ProjectDetails(string? text, IReadOnlyList<string> names)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (Match match in PathOrUrl().Matches(text))
        {
            yield return $"'{match.Value}'";
        }

        foreach (var name in names)
        {
            if (Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(name)}(?![\w-])", RegexOptions.IgnoreCase))
            {
                yield return $"the repository name '{name}'";
            }
        }
    }

    private static string? TaskOf(RepoLocation location)
    {
        var workshop = new Workshop(location.WorktreeTop);
        return workshop.IsWorkshop && ReqFile.Load(workshop.ReqPath).Id is { Length: > 0 } id ? id : null;
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Day(DateTimeOffset time) => time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
