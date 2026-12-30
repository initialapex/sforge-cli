using System.Diagnostics;
using System.Text.Json;
using Sforge.Core.Git;
using Sforge.Core.Tasks;

namespace Sforge.Core.Verify;

/// <summary>
/// Where a carried result comes from: the commit and time of the real check, who carried it over, and why the
/// changes since that commit do not affect the case.
/// </summary>
public sealed record CarriedResult(string VerifiedCommit, DateTimeOffset VerifiedAt, string By, string Reason);

/// <summary>
/// One verification result of an acceptance case, for the commit it covers (T4-7). With <see cref="Carried"/> the
/// case was not checked at <see cref="Commit"/>; the other values are those of the real check.
/// </summary>
public sealed record CaseResult(
    string Case,
    string Level,
    string Result,
    string Commit,
    string By,
    string? Evidence,
    string? Note,
    DateTimeOffset RecordedAt,
    CarriedResult? Carried = null);

/// <summary>
/// The verification results of a workshop: <c>.sforge/verify.json</c>, never committed. Only the newest
/// result of each case counts, and a result covers only the commit it names.
/// </summary>
public sealed class VerifyResults
{
    public const int CurrentVersion = 1;
    public const string FileName = "verify.json";

    /// <summary>The file a writer of <see cref="FileName"/> holds open, so writers take turns.</summary>
    public const string LockFileName = "verify.lock";

    public static IReadOnlyList<string> ResultValues { get; } = ["PASS", "PASS+NOTES", "FAIL", "INCONCLUSIVE"];

    /// <summary>Who recorded a result: the developer, the verifier subagent, or the main session (the default).</summary>
    public static IReadOnlyList<string> Recorders { get; } = ["developer", "verifier", "session"];

    public const string DefaultRecorder = "session";

    public int Version { get; set; } = CurrentVersion;

    public List<CaseResult> Results { get; set; } = [];

    private const int SharingViolation = unchecked((int)0x80070020);
    private static readonly TimeSpan BusyLimit = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string PathFor(Workshop workshop) => Path.Combine(workshop.LocalFolder, FileName);

    public static VerifyResults Load(Workshop workshop)
    {
        try
        {
            var json = WhenFree(() => File.ReadAllText(PathFor(workshop)));
            return JsonSerializer.Deserialize<VerifyResults>(json, JsonOptions) ?? new VerifyResults();
        }
        catch (FileNotFoundException)
        {
            return new VerifyResults();
        }
    }

    /// <summary>Replaces the file in one step, so a reader never sees half of it.</summary>
    public void Save(Workshop workshop)
    {
        var path = PathFor(workshop);
        var temp = path + ".tmp";
        var json = JsonSerializer.Serialize(this, JsonOptions) + "\n";
        WhenFree(() =>
        {
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
            return true;
        });
    }

    /// <summary>Runs a file operation again while another process has the file open, up to <see cref="BusyLimit"/>.</summary>
    private static T WhenFree<T>(Func<T> operation)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return operation();
            }
            catch (Exception exception) when (IsBusy(exception) && waited.Elapsed < BusyLimit)
            {
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>Windows reports a file that is being replaced as "access denied", not as a sharing violation.</summary>
    private static bool IsBusy(Exception exception) =>
        exception is UnauthorizedAccessException or IOException { HResult: SharingViolation };

    /// <summary>The writers' lock, held until it is disposed; null when another process kept it for too long.</summary>
    private static FileStream? TryLock(Workshop workshop)
    {
        var path = Path.Combine(workshop.LocalFolder, LockFileName);
        try
        {
            return WhenFree(() => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (Exception exception) when (IsBusy(exception))
        {
            return null;
        }
    }

    /// <summary>The newest result per case.</summary>
    public IReadOnlyDictionary<string, CaseResult> Latest() =>
        Results.GroupBy(r => r.Case).ToDictionary(g => g.Key, g => g.OrderBy(r => r.RecordedAt).Last(), StringComparer.Ordinal);

    public static bool IsPass(string result) => result is "PASS" or "PASS+NOTES";

    private static bool IsFullSha(string text) => text.Length is 40 or 64 && text.All(char.IsAsciiHexDigit);

    /// <summary>
    /// <c>sforge verify record</c>. With <paramref name="inspectedCommit"/> (empty: the option had no value), the
    /// result is recorded only while HEAD is still that commit.
    /// </summary>
    public static Outcome Record(string directory, string caseId, string result, string? by, string? evidence, string? note, DateTimeOffset now,
        string? lessonsRoot = null, string? inspectedCommit = null)
    {
        var normalized = result.ToUpperInvariant();
        if (!ResultValues.Contains(normalized))
        {
            return Outcome.Error($"Unknown result '{result}'. Use {string.Join(", ", ResultValues)}.");
        }

        var who = (by ?? DefaultRecorder).ToLowerInvariant();
        if (!Recorders.Contains(who))
        {
            return Outcome.Error($"Unknown --by '{by}'. Use {string.Join(", ", Recorders)} ({DefaultRecorder} when --by is left out).");
        }

        if (inspectedCommit is not null && !IsFullSha(inspectedCommit))
        {
            return Outcome.Error($"--commit needs the full sha of the inspected commit (40 or 64 hex digits), not '{inspectedCommit}'.");
        }

        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return Outcome.Error($"{directory} is not inside a workshop.");
        }

        var cases = ReqDocument.Section(ReqFile.Load(workshop.ReqPath).Body, "Acceptance")?.Entries ?? [];
        var entry = cases.FirstOrDefault(c => c.Name == caseId);
        if (entry is null)
        {
            return Outcome.Error($"No acceptance case '{caseId}' in the req file.");
        }

        var level = entry.Field("level") ?? "auto";
        if (level == "manual" && IsPass(normalized) && who != "developer")
        {
            return Outcome.Error($"'{caseId}' is a manual case: only the developer can pass it. Record it with --by developer after they confirm.");
        }

        if (normalized == "PASS+NOTES" && string.IsNullOrWhiteSpace(note))
        {
            return Outcome.Error("PASS+NOTES needs --note.");
        }

        string commit;
        using (var writing = TryLock(workshop))
        {
            if (writing is null)
            {
                return Outcome.Error($"{caseId} was not recorded: another process is writing {FileName} (it holds {LockFileName}). Try again.");
            }

            commit = new GitRunner(workshop.WorktreePath).Run("rev-parse", "HEAD").Output;
            if (inspectedCommit is not null && !string.Equals(inspectedCommit, commit, StringComparison.OrdinalIgnoreCase))
            {
                return Outcome.Stale($"{caseId} was not recorded: HEAD is {commit[..7]}, not the inspected commit {inspectedCommit[..7]}. Check it again at HEAD.",
                    new { reason = "head-moved", caseId, expected = inspectedCommit, head = commit });
            }

            var results = Load(workshop);
            results.Results.Add(new CaseResult(caseId, level, normalized, commit, who, evidence, note, now));
            results.Save(workshop);
        }

        Lessons.LessonCommands.RecordVerification(workshop.WorktreePath, caseId, normalized, note, now, lessonsRoot);
        return Outcome.Ok($"{caseId}: {normalized} at {commit[..7]} (by {who}).", new { caseId, result = normalized, commit });
    }
    /// <summary>
    /// <c>sforge verify carry</c>: the newest pass of an agent or manual case, checked at <paramref name="from"/>, also
    /// covers HEAD. <paramref name="inspectedCommit"/> as in <see cref="Record"/>.
    /// </summary>
    public static Outcome Carry(string directory, string caseId, string? from, string? reason, string? by, DateTimeOffset now,
        string? inspectedCommit = null) => throw new NotImplementedException();
}
