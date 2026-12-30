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
/// says about the case.
/// </summary>
public sealed record CaseVerification(string Id, string? Level, LatestResult? Latest, bool AtHead, bool Ok, string? Problem);

/// <summary>
/// Counts over the cases; every case is in exactly one of ok, unverified, failed (FAIL and INCONCLUSIVE), outdated
/// (a pass recorded before HEAD), and needsDeveloper (a manual case passed at HEAD by someone else).
/// </summary>
public sealed record VerifySummary(int Total, int Ok, int Unverified, int Failed, int Outdated, int NeedsDeveloper, int Carried = 0);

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
            var level = entry.Field("level") ?? result?.Level;
            var problem = ProblemOf(entry.Name, level, result, head);
            cases.Add(new CaseVerification(
                entry.Name,
                level,
                result is null ? null : new LatestResult(result.Result, result.Commit, result.By, result.Evidence, result.Note, result.RecordedAt),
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
        _ when result.Commit != head => $"'{id}' was verified at {Short(result.Commit)}, not at HEAD {Short(head)}: verify it again.",
        _ when level == "manual" && result.By != "developer" => $"'{id}' is manual and needs the developer's confirmation.",
        _ => null,
    };

    private static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    public static VerifySummary Summarize(IReadOnlyList<CaseVerification> cases)
    {
        static bool Passed(CaseVerification c) => c.Latest is { } l && VerifyResults.IsPass(l.Result);
        return new VerifySummary(
            cases.Count,
            cases.Count(c => c.Ok),
            cases.Count(c => c.Latest is null),
            cases.Count(c => c.Latest is not null && !Passed(c)),
            cases.Count(c => Passed(c) && !c.AtHead),
            cases.Count(c => Passed(c) && c.AtHead && !c.Ok));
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
            $"{summary.Ok}/{summary.Total} cases verified at HEAD {Short(head)}."));
        foreach (var problem in cases.Select(c => c.Problem).OfType<string>())
        {
            message.Append("\n- ").Append(problem);
        }

        return Outcome.Ok(message.ToString(), new VerifyListView(head, cases, summary));
    }
}
