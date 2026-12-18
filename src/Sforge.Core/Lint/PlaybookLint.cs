using System.Text.RegularExpressions;
using Sforge.Core.Tasks;

namespace Sforge.Core.Lint;

/// <summary>
/// Checks the forge playbooks of the sforge plugin itself (T3-e): one playbook per task type, every
/// playbook names every shared phase (run or marked n/a), and every referenced phase and principle exists.
/// </summary>
public static partial class PlaybookLint
{
    public static IReadOnlyList<string> SharedPhases { get; } =
        ["start", "spec-gate", "target", "verify", "integrate", "pr", "close"];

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

            // work-step-marker: progress add and check report find these steps in Progress by the phase they name.
            if (type == TaskType.Study)
            {
                var steps = ProgressList.NumberedSteps(text).ToList();
                foreach (var phase in new[] { Phases.Work, Phases.Report })
                {
                    var count = steps.Count(s => ProgressList.NamesPhase(s.FullText, phase));
                    if (count != 1)
                    {
                        problems.Add($"playbooks/{type.ToKey()}.md needs exactly one step that names phase `{phase}` (found {count}).");
                    }
                }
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
}
