using System.Text;
using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>Status of one step in the Progress section.</summary>
public enum StepStatus
{
    Todo,
    Doing,
    Done,
    NotApplicable,
}

/// <summary>One playbook step in Progress: <c>- [x] 9.2 text — note</c>.</summary>
public sealed record ProgressStep(string Id, int Depth, StepStatus Status, string Text, string? Note);

/// <summary>
/// One numbered step of a playbook or phase file: <see cref="FirstSentence"/> is what Progress keeps,
/// <see cref="FullText"/> is the whole step with its continuation lines joined and fenced blocks skipped.
/// </summary>
internal sealed record PlaybookStep(string Number, string FirstSentence, string FullText);

/// <summary>
/// The Progress section of a req file as a checklist (T0-4, T3-e). sforge copies the first sentence of
/// each step of the type's playbook into it, with each shared phase it runs expanded, so the agent cannot
/// shorten or reorder the steps; the agent only changes a step's status through <c>sforge progress set</c>.
/// </summary>
public static partial class ProgressList
{
    [GeneratedRegex(@"^(\d+)\.\s+(.*)$")]
    private static partial Regex NumberedLine();

    [GeneratedRegex(@"Run phase `([a-z-]+)`")]
    private static partial Regex RunPhase();

    [GeneratedRegex(@"^(\s*)- \[(.)\] (\S+) (.*?)(?: — (.*))?$")]
    private static partial Regex StepLine();

    [GeneratedRegex(@"[Pp]hase `([a-z-]+)`")]
    private static partial Regex PhaseName();

    /// <summary>A nested list item: "- ", "* ", or a number and ". " at the start of a continuation line.</summary>
    [GeneratedRegex(@"^(?:[-*]|\d+\.)\s")]
    private static partial Regex NestedListItem();

    private const string NoteSeparator = " — ";

    /// <summary>
    /// The one top-level step that names phase <paramref name="phase"/> (work-step-marker), such as
    /// "Phase `work`: ..."; null with an error when Progress has none or more than one.
    /// </summary>
    public static (ProgressStep? Step, string? Error) PhaseStep(IReadOnlyList<ProgressStep> steps, string phase)
    {
        var named = steps.Where(s => s.Depth == 0 && NamesPhase(s.Text, phase)).ToList();
        return named.Count == 1
            ? (named[0], null)
            : (null, $"Progress needs exactly one top-level step that names phase `{phase}` (found {named.Count}).");
    }

    /// <summary>True when <paramref name="text"/> names phase <paramref name="phase"/>, as in "Phase `work`".</summary>
    public static bool NamesPhase(string text, string phase) =>
        PhaseName().Matches(text).Any(m => m.Groups[1].Value == phase);

    /// <summary>The sub-steps of the step at <paramref name="index"/>: the deeper steps right after it, as [Start, End).</summary>
    public static (int Start, int End) SubSteps(IReadOnlyList<ProgressStep> steps, int index)
    {
        var end = index + 1;
        while (end < steps.Count && steps[end].Depth > steps[index].Depth)
        {
            end++;
        }

        return (index + 1, end);
    }

    /// <summary>Builds the step list from a playbook file and the phase files next to it.</summary>
    public static List<ProgressStep> FromPlaybook(string playbookPath)
    {
        var phasesFolder = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(playbookPath)!)!, "phases");
        var steps = new List<ProgressStep>();
        foreach (var step in NumberedSteps(File.ReadAllText(playbookPath)))
        {
            steps.Add(new ProgressStep(step.Number, 0, StepStatus.Todo, step.FirstSentence, null));
            var phase = ExpandedPhase(step);
            var phaseFile = phase is not null ? Path.Combine(phasesFolder, phase + ".md") : null;
            if (phaseFile is not null && File.Exists(phaseFile))
            {
                foreach (var sub in NumberedSteps(File.ReadAllText(phaseFile)))
                {
                    steps.Add(new ProgressStep($"{step.Number}.{sub.Number}", 1, StepStatus.Todo, sub.FirstSentence, null));
                }
            }
        }

        return steps;
    }

    /// <summary>The phase a step runs and Progress expands: the first <c>Run phase `x`</c> of its first sentence.</summary>
    internal static string? ExpandedPhase(PlaybookStep step) => RunPhases(step.FirstSentence).FirstOrDefault();

    /// <summary>Every phase that <paramref name="text"/> runs with <c>Run phase `x`</c>, in order.</summary>
    internal static IEnumerable<string> RunPhases(string text) =>
        RunPhase().Matches(text).Select(m => m.Groups[1].Value);

    /// <summary>
    /// Numbered top-level list items with their indented continuation lines joined. The lead text (up to
    /// the first fenced block or nested list item) gives the step's first sentence.
    /// </summary>
    internal static IEnumerable<PlaybookStep> NumberedSteps(string markdown)
    {
        string? number = null;
        var text = new StringBuilder();
        var lead = new StringBuilder();
        var leadEnded = false;
        var inFence = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                leadEnded |= number is not null;
                continue;
            }

            if (inFence)
            {
                continue;
            }

            var match = NumberedLine().Match(raw);
            if (match.Success)
            {
                if (number is not null)
                {
                    yield return Step(number, lead, text);
                }

                number = match.Groups[1].Value;
                text.Clear().Append(match.Groups[2].Value);
                lead.Clear().Append(match.Groups[2].Value);
                leadEnded = false;
            }
            else if (number is not null && raw.StartsWith("   ", StringComparison.Ordinal) && raw.Trim().Length > 0)
            {
                text.Append(' ').Append(raw.Trim());
                leadEnded |= NestedListItem().IsMatch(raw.Trim());
                if (!leadEnded)
                {
                    lead.Append(' ').Append(raw.Trim());
                }
            }
            else if (number is not null && raw.Trim().Length > 0)
            {
                // Any other non-indented text ends the step.
                yield return Step(number, lead, text);
                number = null;
            }
        }

        if (number is not null)
        {
            yield return Step(number, lead, text);
        }

        static PlaybookStep Step(string number, StringBuilder lead, StringBuilder text) =>
            new(number, FirstSentence(lead.ToString().Trim()), text.ToString().Trim());
    }

    /// <summary>
    /// <paramref name="lead"/> up to and including the first <c>.</c>, <c>!</c> or <c>?</c> that is followed
    /// by whitespace or the end, not counting marks inside backticks or parentheses; the whole text without one.
    /// </summary>
    private static string FirstSentence(string lead)
    {
        var inCode = false;
        var depth = 0;
        for (var i = 0; i < lead.Length; i++)
        {
            var c = lead[i];
            if (c == '`')
            {
                inCode = !inCode;
            }
            else if (inCode)
            {
                continue;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 && c is ('.' or '!' or '?') && (i + 1 == lead.Length || char.IsWhiteSpace(lead[i + 1])))
            {
                return lead[..(i + 1)];
            }
        }

        return lead;
    }

    public static string Render(IEnumerable<ProgressStep> steps)
    {
        var sb = new StringBuilder();
        sb.Append("<!-- Written by sforge from the playbook. Change a step only with: sforge progress set <id> <done|doing|todo|na> [--note \"...\"] -->\n");
        foreach (var step in steps)
        {
            var mark = step.Status switch
            {
                StepStatus.Done => 'x',
                StepStatus.Doing => '~',
                StepStatus.NotApplicable => '-',
                _ => ' ',
            };
            sb.Append(new string(' ', step.Depth * 2))
                .Append("- [").Append(mark).Append("] ").Append(step.Id).Append(' ').Append(step.Text);
            if (!string.IsNullOrWhiteSpace(step.Note))
            {
                sb.Append(NoteSeparator).Append(step.Note.Replace('\n', ' ').Trim());
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    public static List<ProgressStep> Parse(string sectionText)
    {
        var steps = new List<ProgressStep>();
        foreach (var line in sectionText.Replace("\r\n", "\n").Split('\n'))
        {
            var match = StepLine().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var status = match.Groups[2].Value switch
            {
                "x" => StepStatus.Done,
                "~" => StepStatus.Doing,
                "-" => StepStatus.NotApplicable,
                _ => StepStatus.Todo,
            };
            var note = match.Groups[5].Success && match.Groups[5].Value.Length > 0 ? match.Groups[5].Value : null;
            steps.Add(new ProgressStep(match.Groups[3].Value, match.Groups[1].Value.Length / 2, status, match.Groups[4].Value, note));
        }

        return steps;
    }

    public static bool TryParseStatus(string? text, out StepStatus status)
    {
        status = text switch
        {
            "done" => StepStatus.Done,
            "doing" => StepStatus.Doing,
            "todo" => StepStatus.Todo,
            "na" => StepStatus.NotApplicable,
            _ => (StepStatus)(-1),
        };
        return Enum.IsDefined(status);
    }
}
