using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    CarriedResult? Carried = null)
{
    /// <summary>The commit at which the case was really checked: <see cref="Commit"/>, unless the result was carried.</summary>
    [JsonIgnore]
    public string VerifiedCommit => Carried?.VerifiedCommit ?? Commit;
}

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

    /// <summary>Only agent and manual cases can be carried; an auto case (also one without a level) runs again at HEAD.</summary>
    internal static bool CanCarry(string? level) => level is "agent" or "manual";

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

        if (!TryPrepare(directory, caseId, by, inspectedCommit, out var request, out var refusal))
        {
            return refusal;
        }

        var (workshop, level, who) = request;
        if (level == "manual" && IsPass(normalized) && who != "developer")
        {
            return Outcome.Error($"'{caseId}' is a manual case: only the developer can pass it. Record it with --by developer after they confirm.");
        }

        if (normalized == "PASS+NOTES" && string.IsNullOrWhiteSpace(note))
        {
            return Outcome.Error("PASS+NOTES needs --note.");
        }

        var outcome = Write(workshop, caseId, inspectedCommit, (results, head) =>
        {
            results.Results.Add(new CaseResult(caseId, level, normalized, head, who, evidence, note, now));
            return Outcome.Ok($"{caseId}: {normalized} at {head[..7]} (by {who}).", new { caseId, result = normalized, commit = head });
        });
        if (outcome.ExitCode == ExitCodes.Ok)
        {
            Lessons.LessonCommands.RecordVerification(workshop.WorktreePath, caseId, normalized, note, now, lessonsRoot);
        }

        return outcome;
    }

    /// <summary>
    /// <c>sforge verify carry</c>: the newest pass of an agent or manual case, checked at <paramref name="from"/>, also
    /// covers HEAD. <paramref name="inspectedCommit"/> as in <see cref="Record"/>.
    /// </summary>
    public static Outcome Carry(string directory, string caseId, string? from, string? reason, string? by, DateTimeOffset now,
        string? inspectedCommit = null)
    {
        if (from is null || !IsFullSha(from))
        {
            return Outcome.Error($"--from needs the full sha of the commit where the case was verified (40 or 64 hex digits), not '{from}'.");
        }

        // The argument parser takes the next word as a value, so "--reason --by verifier" arrives here as the reason "--by".
        if (string.IsNullOrWhiteSpace(reason) || reason.StartsWith("--", StringComparison.Ordinal))
        {
            return Outcome.Error("--reason is needed: say why the changes since --from do not affect the case.");
        }

        if (!TryPrepare(directory, caseId, by, inspectedCommit, out var request, out var refusal))
        {
            return refusal;
        }

        var (workshop, level, who) = request;
        if (!CanCarry(level))
        {
            return Outcome.Error($"'{caseId}' is not an agent or manual case: run it again at HEAD instead of carrying its result.");
        }

        return Write(workshop, caseId, inspectedCommit, (results, head) =>
        {
            var newest = results.Latest().GetValueOrDefault(caseId);
            if (newest is null)
            {
                return Outcome.Error($"'{caseId}' has no verification result to carry.");
            }

            if (!IsPass(newest.Result))
            {
                return Outcome.Error($"The newest result of '{caseId}' is {newest.Result}: only a pass can be carried.");
            }

            if (newest.Commit == head)
            {
                return Outcome.Error($"The newest result of '{caseId}' already covers HEAD {head[..7]}: nothing to carry.");
            }

            if (level == "manual" && newest.By != "developer")
            {
                return Outcome.Error($"'{caseId}' is a manual case that {newest.By} passed: only a pass of the developer can be carried.");
            }

            var verified = newest.VerifiedCommit;
            if (!string.Equals(from, verified, StringComparison.OrdinalIgnoreCase))
            {
                return Outcome.Error($"'{caseId}' was verified at {verified}, not at --from {from}. Check the changes since {verified} and pass that commit.");
            }

            if (!new GitRunner(workshop.WorktreePath).IsAncestor(verified, head))
            {
                return Outcome.Error($"{verified} is not an ancestor of HEAD {head[..7]}: verify '{caseId}' again.");
            }

            var origin = new CarriedResult(verified, newest.Carried?.VerifiedAt ?? newest.RecordedAt, who, reason.Trim());
            results.Results.Add(newest with { Level = level, Commit = head, RecordedAt = now, Carried = origin });
            return Outcome.Ok($"{caseId}: {newest.Result} of {verified[..7]} carried over to {head[..7]} (by {who}).",
                new { caseId, result = newest.Result, commit = head, carried = origin });
        });
    }

    /// <summary>Where a new result goes, the case's level in the req file, and who writes it.</summary>
    private sealed record WriteRequest(Workshop Workshop, string Level, string Who);

    /// <summary>The checks of every writer that do not depend on HEAD or the stored results.</summary>
    private static bool TryPrepare(string directory, string caseId, string? by, string? inspectedCommit,
        [NotNullWhen(true)] out WriteRequest? request, [NotNullWhen(false)] out Outcome? refusal)
    {
        request = null;
        refusal = null;
        var who = (by ?? DefaultRecorder).ToLowerInvariant();
        if (!Recorders.Contains(who))
        {
            refusal = Outcome.Error($"Unknown --by '{by}'. Use {string.Join(", ", Recorders)} ({DefaultRecorder} when --by is left out).");
            return false;
        }

        if (inspectedCommit is not null && !IsFullSha(inspectedCommit))
        {
            refusal = Outcome.Error($"--commit needs the full sha of the inspected commit (40 or 64 hex digits), not '{inspectedCommit}'.");
            return false;
        }

        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            refusal = Outcome.Error($"{directory} is not inside a workshop.");
            return false;
        }

        var cases = ReqDocument.Section(ReqFile.Load(workshop.ReqPath).Body, "Acceptance")?.Entries ?? [];
        var entry = cases.FirstOrDefault(c => c.Name == caseId);
        if (entry is null)
        {
            refusal = Outcome.Error($"No acceptance case '{caseId}' in the req file.");
            return false;
        }

        request = new WriteRequest(workshop, entry.Field("level") ?? "auto", who);
        return true;
    }

    /// <summary>
    /// Runs <paramref name="add"/> on the stored results and HEAD while holding the writers' lock, and saves the results
    /// when it answers ok. Refuses without running it when HEAD is no longer <paramref name="inspectedCommit"/>.
    /// </summary>
    private static Outcome Write(Workshop workshop, string caseId, string? inspectedCommit, Func<VerifyResults, string, Outcome> add)
    {
        using var writing = TryLock(workshop);
        if (writing is null)
        {
            return Outcome.Error($"{caseId} was not recorded: another process is writing {FileName} (it holds {LockFileName}). Try again.");
        }

        var head = new GitRunner(workshop.WorktreePath).Run("rev-parse", "HEAD").Output;
        if (inspectedCommit is not null && !string.Equals(inspectedCommit, head, StringComparison.OrdinalIgnoreCase))
        {
            return Outcome.Stale($"{caseId} was not recorded: HEAD is {head[..7]}, not the inspected commit {inspectedCommit[..7]}. Check it again at HEAD.",
                new { reason = "head-moved", caseId, expected = inspectedCommit, head });
        }

        var stored = Load(workshop);
        var outcome = add(stored, head);
        if (outcome.ExitCode == ExitCodes.Ok)
        {
            stored.Save(workshop);
        }

        return outcome;
    }
}
