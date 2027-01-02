using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>The spec gate (T2-4): the checks a req file must pass before the target phase.</summary>
public static partial class SpecCheck
{
    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*\.[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex CaseIdPattern();

    public static IReadOnlyList<string> Levels { get; } = ["auto", "agent", "manual"];

    public static IReadOnlyList<string> ReviewValues { get; } = ["no", "needed", "done"];

    public static IReadOnlyList<string> DesignKinds { get; } = ["class", "sequence", "none"];

    public static IReadOnlyList<string> DesignStates { get; } = ["before", "after"];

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

        AddDesignProblems(problems, ReqDocument.Section(req.Body, "Design")?.Entries ?? []);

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

    /// <summary>The section is optional, and so are an entry's title and flow: only what is written is checked.</summary>
    private static void AddDesignProblems(List<string> problems, IReadOnlyList<ReqEntry> entries)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var flowStates = new HashSet<(string Flow, string State)>();
        foreach (var entry in entries)
        {
            if (!names.Add(entry.Name))
            {
                problems.Add($"Design entry '{entry.Name}' appears twice.");
            }

            var kind = entry.Field("kind");
            var diagrams = entry.Blocks.Where(b => b.IsMermaid).ToList();
            if (kind is null || !DesignKinds.Contains(kind))
            {
                problems.Add($"Design entry '{entry.Name}' needs '- kind: class', 'sequence', or 'none'.");
            }
            else if (kind == "none")
            {
                if (string.IsNullOrWhiteSpace(entry.Field("why")))
                {
                    problems.Add($"Design entry '{entry.Name}' has kind none and needs '- why:'.");
                }
            }
            else if (diagrams.All(d => string.IsNullOrWhiteSpace(d.Content)))
            {
                problems.Add($"Design entry '{entry.Name}' has no diagram: write it in a ```mermaid block.");
            }

            if (diagrams.Count > 1)
            {
                problems.Add($"Design entry '{entry.Name}' has {diagrams.Count} mermaid blocks; use one entry for each diagram.");
            }

            var state = entry.Field("state");
            if (state is null)
            {
                continue;
            }

            if (!DesignStates.Contains(state))
            {
                problems.Add($"Design entry '{entry.Name}' has state '{state}'; use before or after.");
            }
            else if (kind == "sequence" && entry.Field("flow") is { Length: > 0 } flow && !flowStates.Add((flow, state)))
            {
                problems.Add($"Design entry '{entry.Name}' is a second diagram of flow '{flow}' with state '{state}'.");
            }
        }
    }

    private static void AddSourceProblem(List<string> problems, string label, ReqEntry entry, ThreadMessageLookup threads)
    {
        if (ReqSources.Of(entry, threads) is { Problem: { } problem })
        {
            problems.Add($"{label} has a broken '- source:': {problem}");
        }
    }
}
