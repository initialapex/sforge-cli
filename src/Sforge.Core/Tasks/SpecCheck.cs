using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>The spec gate (T2-4): the checks a req file must pass before the target phase.</summary>
public static partial class SpecCheck
{
    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\.[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex CaseIdPattern();

    public static IReadOnlyList<string> Levels { get; } = ["auto", "agent", "manual"];

    public static IReadOnlyList<string> ReviewValues { get; } = ["no", "needed", "done"];

    public static bool IsCaseId(string id) => CaseIdPattern().IsMatch(id);

    /// <summary>Returns the problems of a req file outside a workshop: every <c>source:</c> names a missing thread.</summary>
    public static IReadOnlyList<string> Run(ReqFile req) => Run(req, ReqSources.None);

    /// <summary>Returns the problems; an empty list means the gate passes.</summary>
    public static IReadOnlyList<string> Run(ReqFile req, ThreadMessageLookup threads)
    {
        var problems = new List<string>();

        if (ReqDocument.Section(req.Body, "Goal") is not { Content.Length: > 0 })
        {
            problems.Add("Goal is empty: restate the request in your own words.");
        }

        var open = ReqDocument.Section(req.Body, "Open");
        foreach (var entry in open?.Entries ?? [])
        {
            problems.Add($"Open question '{entry.Name}' is not answered: ask the developer, then move the answer to Decisions.");
            AddSourceProblem(problems, $"Open question '{entry.Name}'", entry, threads);
        }

        foreach (var entry in ReqDocument.Section(req.Body, "Decisions")?.Entries ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.Field("decision")) || string.IsNullOrWhiteSpace(entry.Field("why")))
            {
                problems.Add($"Decision '{entry.Name}' needs both '- decision:' and '- why:'.");
            }

            AddSourceProblem(problems, $"Decision '{entry.Name}'", entry, threads);
        }

        if (ReqDocument.Section(req.Body, "Design") is { Entries.Count: > 0 })
        {
            throw new NotImplementedException("The checks of the Design section.");
        }

        var cases = ReqDocument.Section(req.Body, "Acceptance")?.Entries ?? [];
        // check: a study verifies no change, so it needs no acceptance case.
        if (cases.Count == 0 && req.Type != TaskType.Study.ToKey())
        {
            problems.Add("Acceptance has no case: write at least one case '### <feature>.<case>'.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in cases)
        {
            if (!IsCaseId(entry.Name))
            {
                problems.Add($"Case '{entry.Name}' is not an id of the form <feature>.<case>, such as device-list.reconnect-refresh.");
            }

            if (!seen.Add(entry.Name))
            {
                problems.Add($"Case '{entry.Name}' appears twice.");
            }

            var level = entry.Field("level");
            if (level is null || !Levels.Contains(level))
            {
                problems.Add($"Case '{entry.Name}' needs '- level: auto', 'agent', or 'manual'.");
            }

            var review = entry.Field("review") ?? "no";
            if (!ReviewValues.Contains(review))
            {
                problems.Add($"Case '{entry.Name}' has review '{review}'; use no, needed, or done.");
            }
            else if (review == "needed")
            {
                problems.Add($"Case '{entry.Name}' waits for the developer's review (review: needed).");
            }

            if (string.IsNullOrWhiteSpace(entry.Field("steps")))
            {
                problems.Add($"Case '{entry.Name}' has no '- steps:' (action -> observable result).");
            }
        }

        return problems;
    }

    private static void AddSourceProblem(List<string> problems, string label, ReqEntry entry, ThreadMessageLookup threads)
    {
        if (ReqSources.Of(entry, threads) is { Problem: { } problem })
        {
            problems.Add($"{label} has a broken '- source:': {problem}");
        }
    }
}
