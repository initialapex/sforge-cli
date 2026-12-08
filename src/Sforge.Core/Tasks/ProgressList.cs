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
/// The Progress section of a req file as a checklist (T0-4, T3-e). sforge copies the type's playbook
/// into it verbatim, with each shared phase it runs expanded, so the agent cannot shorten or reorder
/// the steps; the agent only changes a step's status through <c>sforge progress set</c>.
/// </summary>
public static partial class ProgressList
{
    [GeneratedRegex(@"^(\d+)\.\s+(.*)$")]
    private static partial Regex NumberedLine();

    [GeneratedRegex(@"Run phase `([a-z-]+)`")]
    private static partial Regex RunPhase();

    [GeneratedRegex(@"^(\s*)- \[(.)\] (\S+) (.*?)(?: — (.*))?$")]
    private static partial Regex StepLine();

    private const string NoteSeparator = " — ";

    /// <summary>Builds the step list from a playbook file and the phase files next to it.</summary>
    public static List<ProgressStep> FromPlaybook(string playbookPath)
    {
        var phasesFolder = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(playbookPath)!)!, "phases");
        var steps = new List<ProgressStep>();
        foreach (var (number, text) in NumberedSteps(File.ReadAllText(playbookPath)))
        {
            steps.Add(new ProgressStep(number, 0, StepStatus.Todo, text, null));
            var phase = RunPhase().Match(text);
            var phaseFile = phase.Success ? Path.Combine(phasesFolder, phase.Groups[1].Value + ".md") : null;
            if (phaseFile is not null && File.Exists(phaseFile))
            {
                foreach (var (sub, subText) in NumberedSteps(File.ReadAllText(phaseFile)))
                {
                    steps.Add(new ProgressStep($"{number}.{sub}", 1, StepStatus.Todo, subText, null));
                }
            }
        }

        return steps;
    }

    /// <summary>Numbered top-level list items with their indented continuation lines joined.</summary>
    internal static IEnumerable<(string Number, string Text)> NumberedSteps(string markdown)
    {
        string? number = null;
        var text = new StringBuilder();
        var inFence = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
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
                    yield return (number, text.ToString().Trim());
                }

                number = match.Groups[1].Value;
                text.Clear().Append(match.Groups[2].Value);
            }
            else if (number is not null && raw.StartsWith("   ", StringComparison.Ordinal) && raw.Trim().Length > 0)
            {
                text.Append(' ').Append(raw.Trim());
            }
            else if (number is not null && raw.Trim().Length > 0)
            {
                // Any other non-indented text ends the step.
                yield return (number, text.ToString().Trim());
                number = null;
            }
        }

        if (number is not null)
        {
            yield return (number, text.ToString().Trim());
        }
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
