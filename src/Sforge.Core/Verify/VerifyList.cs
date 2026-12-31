using System.Globalization;
using System.Text;
using Sforge.Core.Git;
using Sforge.Core.Tasks;

namespace Sforge.Core.Verify;

/// <summary>The newest result of a case as <c>sforge verify list</c> prints it.</summary>
public sealed record LatestResult(string Result, string Commit, string By, string? Evidence, string? Note, DateTimeOffset RecordedAt,
    CarriedResult? Carried = null);

/// <summary>
/// One acceptance case and its newest result. <see cref="Ok"/> and <see cref="Problem"/> are what <c>check pr</c>
/// says about the case. <see cref="AtHead"/> also holds for a pass that was carried over to HEAD.
/// </summary>
public sealed record CaseVerification(string Id, string? Level, LatestResult? Latest, bool AtHead, bool Ok, string? Problem);

/// <summary>
/// Counts over the cases; every case is in exactly one of ok, unverified, failed (FAIL and INCONCLUSIVE), outdated
/// (a pass that does not cover HEAD, or a carried pass of a case that is now auto), and needsDeveloper (a manual case
/// whose pass covers HEAD but is someone else's). Carried counts the ok cases whose pass was carried over to HEAD.
/// </summary>
public sealed record VerifySummary(int Total, int Ok, int Unverified, int Failed, int Outdated, int NeedsDeveloper, int Carried);

public sealed record VerifyListView(string Head, IReadOnlyList<CaseVerification> Cases, VerifySummary Summary);

/// <summary><c>sforge verify list</c>, and the per-case rule that <c>check pr</c> applies.</summary>
public static class VerifyList
{
    /// <summary>Every acceptance case of <paramref name="req"/>, in req order, judged against <paramref name="head"/>.</summary>
    public static IReadOnlyList<CaseVerification> Evaluate(ReqFile req, VerifyResults results, string head)
    {
        var latest = results.Latest();
        var cases = new List<CaseVerification>();
        foreach (var entry in ReqDocument.Section(req.Body, "Acceptance")?.Entries ?? [])
        {
            latest.TryGetValue(entry.Name, out var result);
            // The req file's level counts: a case made manual after a session recorded it still needs the developer.
            // Without a level the case is auto, and a carried result must not hide that.
            var level = entry.Field("level") ?? (result?.Carried is null ? result?.Level : "auto");
            var problem = ProblemOf(entry.Name, level, result, head);
            cases.Add(new CaseVerification(
                entry.Name,
                level,
                result is null ? null : new LatestResult(result.Result, result.Commit, result.By, result.Evidence, result.Note, result.RecordedAt, result.Carried),
                result is not null && result.Commit == head,
                problem is null,
                problem));
        }

        return cases;
    }

    /// <summary>What <c>check pr</c> says about one case, or null when the case lets the PR open.</summary>
    private static string? ProblemOf(string id, string? level, CaseResult? result, string head) => result switch
    {
        null => $"'{id}' has no verification result.",
        _ when !VerifyResults.IsPass(result.Result) => $"'{id}' is {result.Result}.",
        _ when result.Commit != head => $"'{id}' was verified at {Short(result.VerifiedCommit)}, not at HEAD {Short(head)}: verify it again.",
        _ when IsCarriedAuto(level, result.Carried) =>
            $"'{id}' is an auto case, but its result was carried over from {Short(result.VerifiedCommit)}: verify it again at HEAD {Short(head)}.",
        _ when level == "manual" && result.By != "developer" => $"'{id}' is manual and needs the developer's confirmation.",
        _ => null,
    };

    /// <summary>The case became auto after its result was carried over.</summary>
    private static bool IsCarriedAuto(string? level, CarriedResult? carried) => carried is not null && !VerifyResults.CanCarry(level);

    /// <summary>The cases that are ok because a result was carried over to HEAD, in req order.</summary>
    internal static IEnumerable<(string Id, CarriedResult Carried)> CarriedCases(IEnumerable<CaseVerification> cases) =>
        cases.Where(c => c.Ok && c.Latest?.Carried is not null).Select(c => (c.Id, c.Latest!.Carried!));

    /// <summary>One list item for a carried case; a reason with line breaks stays on the line.</summary>
    internal static string CarriedItem(string quotedId, CarriedResult carried) =>
        $"- {quotedId} was verified at {Short(carried.VerifiedCommit)}, carried over by {carried.By}: {carried.Reason.ReplaceLineEndings(" ")}";

    private static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    public static VerifySummary Summarize(IReadOnlyList<CaseVerification> cases)
    {
        static bool Passed(CaseVerification c) => c.Latest is { } l && VerifyResults.IsPass(l.Result);
        static bool Outdated(CaseVerification c) => Passed(c) && (!c.AtHead || IsCarriedAuto(c.Level, c.Latest?.Carried));
        return new VerifySummary(
            cases.Count,
            cases.Count(c => c.Ok),
            cases.Count(c => c.Latest is null),
            cases.Count(c => c.Latest is not null && !Passed(c)),
            cases.Count(Outdated),
            cases.Count(c => Passed(c) && !Outdated(c) && !c.Ok),
            CarriedCases(cases).Count());
    }

    public static Outcome Run(string directory)
    {
        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return Outcome.Error($"{directory} is not inside a workshop. Run this in a task worktree (sforge list shows them).");
        }

        var head = new GitRunner(workshop.WorktreePath).Run("rev-parse", "HEAD").Output;
        IReadOnlyList<CaseVerification> cases;
        try
        {
            cases = Evaluate(ReqFile.Load(workshop.ReqPath), VerifyResults.Load(workshop), head);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException
                                               or System.Text.Json.JsonException)
        {
            return Outcome.Error($"Cannot read the req file or {VerifyResults.FileName} of this workshop: {exception.Message}");
        }
        var summary = Summarize(cases);
        var message = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
            $"{summary.Ok}/{summary.Total} cases verified at HEAD {Short(head)}{(summary.Carried > 0 ? $", {summary.Carried} of them carried over" : "")}."));
        foreach (var problem in cases.Select(c => c.Problem).OfType<string>())
        {
            message.Append("\n- ").Append(problem);
        }

        foreach (var (id, carried) in CarriedCases(cases))
        {
            message.Append('\n').Append(CarriedItem($"'{id}'", carried));
        }

        return Outcome.Ok(message.ToString(), new VerifyListView(head, cases, summary));
    }
}
