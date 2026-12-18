using System.Text.RegularExpressions;
using Sforge.Core.Tasks;

namespace Sforge.Core.Lint;

/// <summary>
/// Checks the forge playbooks of the sforge plugin itself (T3-e): one playbook per task type, every
/// playbook names every shared phase (run or marked n/a), every referenced phase and principle exists, and
/// the first sentences that Progress keeps carry their phase markers and stay short.
/// </summary>
public static partial class PlaybookLint
{
    public static IReadOnlyList<string> SharedPhases { get; } =
        ["start", "spec-gate", "target", "verify", "integrate", "pr", "close"];

    /// <summary>The longest first sentence a step may have, about two lines of Progress (lint-length-cap).</summary>
    public const int MaxFirstSentenceLength = 200;

    [GeneratedRegex(@"[Pp]hase `([a-z-]+)`")]
    private static partial Regex PhaseReference();

    [GeneratedRegex(@"`(principle-[a-z-]+)`")]
    private static partial Regex PrincipleReference();

    public static Outcome Run(string pluginRoot)
    {
        var forge = Path.Combine(pluginRoot, "skills", "forge");
        if (!Directory.Exists(forge))
        {
            return Outcome.Error($"{pluginRoot} has no skills/forge folder.");
        }

        var problems = new List<string>();
        foreach (var phase in SharedPhases)
        {
            if (!File.Exists(Path.Combine(forge, "phases", phase + ".md")))
            {
                problems.Add($"phases/{phase}.md is missing.");
            }
        }

        var files = new List<string> { Path.Combine(forge, "SKILL.md") };
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in TaskTypes.All)
        {
            var path = Path.Combine(forge, "playbooks", type.ToKey() + ".md");
            if (!File.Exists(path))
            {
                problems.Add($"playbooks/{type.ToKey()}.md is missing.");
                continue;
            }

            files.Add(path);
            var text = File.ReadAllText(path);
            var named = PhaseReference().Matches(text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            foreach (var phase in SharedPhases.Where(p => !named.Contains(p)))
            {
                problems.Add($"playbooks/{type.ToKey()}.md does not name phase `{phase}` (run it, or mark it n/a).");
            }

            // A study's own phases are known only in study.md.
            var ownPhases = type == TaskType.Study ? Phases.Study : [];
            foreach (var unknown in named.Where(p => !SharedPhases.Contains(p) && !ownPhases.Contains(p)))
            {
                problems.Add($"playbooks/{type.ToKey()}.md names an unknown phase `{unknown}`.");
            }

            // Progress keeps only first sentences, so the markers it reads must sit in them (lint-phase-markers).
            var file = $"playbooks/{type.ToKey()}.md";
            var steps = ProgressList.NumberedSteps(text).ToList();
            foreach (var step in steps)
            {
                var runFirst = ProgressList.RunPhases(step.FirstSentence).ToHashSet(StringComparer.Ordinal);
                foreach (var late in ProgressList.RunPhases(step.FullText).Where(p => !runFirst.Contains(p)).Distinct())
                {
                    problems.Add($"{file} step {step.Number} runs phase `{late}` after its first sentence.");
                }

                if (ProgressList.ExpandedPhase(step) is { } phase)
                {
                    expanded.Add(phase);
                }
            }

            problems.AddRange(OverCap(file, steps));

            // work-step-marker: progress add and check report find these steps in Progress by the phase they name.
            if (type == TaskType.Study)
            {
                foreach (var phase in new[] { Phases.Work, Phases.Report })
                {
                    var count = steps.Count(s => ProgressList.NamesPhase(s.FirstSentence, phase));
                    if (count != 1)
                    {
                        problems.Add($"{file} needs exactly one step that names phase `{phase}` in its first sentence (found {count}).");
                    }
                }
            }
        }

        // cap-scope: only the phase files a playbook expands reach Progress.
        foreach (var phase in expanded.Order(StringComparer.Ordinal))
        {
            var path = Path.Combine(forge, "phases", phase + ".md");
            if (File.Exists(path))
            {
                problems.AddRange(OverCap($"phases/{phase}.md", ProgressList.NumberedSteps(File.ReadAllText(path))));
            }
        }

        files.AddRange(Directory.EnumerateFiles(Path.Combine(forge, "phases"), "*.md"));
        foreach (var file in files)
        {
            foreach (Match match in PrincipleReference().Matches(File.ReadAllText(file)))
            {
                var skill = Path.Combine(pluginRoot, "skills", match.Groups[1].Value, "SKILL.md");
                if (!File.Exists(skill))
                {
                    problems.Add($"{Path.GetFileName(file)} references {match.Groups[1].Value}, which does not exist.");
                }
            }
        }

        return problems.Count == 0
            ? Outcome.Ok($"The playbooks are consistent ({TaskTypes.All.Count} types, {SharedPhases.Count} shared phases).")
            : Outcome.Error("Playbook problems:\n- " + string.Join("\n- ", problems.Distinct()), new { problems });
    }

    /// <summary>The steps of <paramref name="file"/> whose first sentence is longer than <see cref="MaxFirstSentenceLength"/>.</summary>
    private static IEnumerable<string> OverCap(string file, IEnumerable<PlaybookStep> steps) =>
        steps.Where(s => s.FirstSentence.Length > MaxFirstSentenceLength)
            .Select(s => $"{file} step {s.Number}: the first sentence has {s.FirstSentence.Length} characters (at most {MaxFirstSentenceLength}).");
}
