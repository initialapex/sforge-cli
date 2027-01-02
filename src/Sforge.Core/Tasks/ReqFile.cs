using System.Globalization;
using System.Text;

namespace Sforge.Core.Tasks;

/// <summary>Phases of a task (T3). The value is stored in the req file frontmatter.</summary>
public static class Phases
{
    public const string Spec = "spec";
    public const string Target = "target";
    public const string Implement = "implement";
    public const string Verify = "verify";
    public const string Integrate = "integrate";
    public const string Pr = "pr";
    public const string Plan = "plan";
    public const string Work = "work";
    public const string Report = "report";

    /// <summary>The phases of every type but study.</summary>
    public static IReadOnlyList<string> All { get; } = [Spec, Target, Implement, Verify, Integrate, Pr];

    /// <summary>The phases of a study, which ends in a report instead of a merge.</summary>
    public static IReadOnlyList<string> Study { get; } = [Plan, Work, Report];

    /// <summary>The phases of the task type <paramref name="type"/> (its key, such as <c>study</c>).</summary>
    public static IReadOnlyList<string> For(string? type) => type == TaskType.Study.ToKey() ? Study : All;
}

/// <summary>
/// The req file of a workshop (W-05): YAML-style frontmatter plus the sections
/// Goal, Decisions, Design (optional), Acceptance, Open, and Progress. The file is never committed (T3-b).
/// </summary>
public sealed class ReqFile
{
    public const int CurrentVersion = 1;

    public static readonly IReadOnlyList<string> Sections = ["Goal", "Decisions", "Design", "Acceptance", "Open", "Progress"];

    /// <summary>Frontmatter keys and values in file order.</summary>
    public IReadOnlyDictionary<string, string> Frontmatter { get; }

    public string Body { get; }

    private ReqFile(IReadOnlyDictionary<string, string> frontmatter, string body)
    {
        Frontmatter = frontmatter;
        Body = body;
    }

    public string? Get(string key) => Frontmatter.TryGetValue(key, out var value) ? value : null;

    public string? Id => Get("id");
    public string? Title => Get("title");
    public string? Type => Get("type");
    public string? Phase => Get("phase");
    public string? Branch => Get("branch");
    public string? Base => Get("base");
    public string? At => Get("at");

    /// <summary>
    /// Builds the content of a new req file; <paramref name="at"/> is the start commit of a study, <paramref name="issue"/>
    /// the URL of the tracker's issue the task works on (issue-to-task).
    /// </summary>
    public static string CreateSkeleton(TaskId id, TaskType type, string title, string branch, string baseRef,
        DateTimeOffset created, string? at = null, string? issue = null)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append(CultureInfo.InvariantCulture, $"sforge-req: {CurrentVersion}\n");
        sb.Append(CultureInfo.InvariantCulture, $"id: {id.Value}\n");
        sb.Append(CultureInfo.InvariantCulture, $"title: {Quote(title)}\n");
        sb.Append(CultureInfo.InvariantCulture, $"type: {type.ToKey()}\n");
        sb.Append(CultureInfo.InvariantCulture, $"phase: {Phases.For(type.ToKey())[0]}\n");
        sb.Append(CultureInfo.InvariantCulture, $"branch: {branch}\n");
        sb.Append(CultureInfo.InvariantCulture, $"base: {baseRef}\n");
        if (at is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"at: {at}\n");
        }

        if (issue is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"issue: {issue}\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"created: {created.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)}\n");
        sb.Append("---\n\n");
        sb.Append("## Goal\n\n<!-- One or two sentences: the problem to solve or the outcome wanted. -->\n\n");
        sb.Append("## Decisions\n\n<!-- Decisions made by the developer: scope, framework, architecture, data flow; one reason each. -->\n\n");
        sb.Append("## Design\n\n<!-- Optional: class and sequence diagrams, one entry each with kind, title, why, and a mermaid block. -->\n\n");
        sb.Append("## Acceptance\n\n<!-- Acceptance cases with stable ids <feature>.<case> and a level: auto, agent, or manual. -->\n\n");
        sb.Append("## Open\n\n<!-- Questions waiting for the developer. Move each answer to Decisions and delete the question. -->\n\n");
        sb.Append("## Progress\n\n<!-- Synced from the todo list by a hook. Do not edit by hand. -->\n");
        return sb.ToString();
    }

    public static ReqFile Load(string path) => Parse(File.ReadAllText(path));

    public static ReqFile Parse(string text)
    {
        var normalized = text.Replace("\r\n", "\n");
        var frontmatter = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return new ReqFile(frontmatter, normalized);
        }

        var end = normalized.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidDataException("The req file frontmatter is not closed with ---.");
        }

        foreach (var line in normalized[4..end].Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            frontmatter[line[..colon].Trim()] = Unquote(line[(colon + 1)..].Trim());
        }

        return new ReqFile(frontmatter, normalized[(end + 5)..]);
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        return value;
    }
}
