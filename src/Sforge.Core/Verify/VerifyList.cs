using Sforge.Core.Tasks;

namespace Sforge.Core.Verify;

/// <summary>The newest result of a case as <c>sforge verify list</c> prints it.</summary>
public sealed record LatestResult(string Result, string Commit, string By, string? Evidence, string? Note, DateTimeOffset RecordedAt);

/// <summary>
/// One acceptance case and its newest result. <see cref="Ok"/> and <see cref="Problem"/> are what <c>check pr</c>
/// says about the case.
/// </summary>
public sealed record CaseVerification(string Id, string? Level, LatestResult? Latest, bool AtHead, bool Ok, string? Problem);

/// <summary>Counts over the cases: failed holds FAIL and INCONCLUSIVE, outdated a pass recorded before HEAD.</summary>
public sealed record VerifySummary(int Total, int Ok, int Unverified, int Failed, int Outdated);

public sealed record VerifyListView(string Head, IReadOnlyList<CaseVerification> Cases, VerifySummary Summary);

/// <summary><c>sforge verify list</c>, and the per-case rule that <c>check pr</c> applies.</summary>
public static class VerifyList
{
    /// <summary>Every acceptance case of <paramref name="req"/>, in req order, judged against <paramref name="head"/>.</summary>
    public static IReadOnlyList<CaseVerification> Evaluate(ReqFile req, VerifyResults results, string head) =>
        throw new NotImplementedException();

    public static Outcome Run(string directory) => throw new NotImplementedException();
}
