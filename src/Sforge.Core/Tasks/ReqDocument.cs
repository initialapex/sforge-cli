using System.Text;
using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>A fenced block of an entry; <see cref="Content"/> is the text between the fence lines, without its last line break.</summary>
public sealed record FencedBlock(string Language, string Content);

/// <summary>
/// An entry of a req file section: <c>### name</c> followed by <c>- key: value</c> fields, and the fenced blocks
/// between or after them.
/// </summary>
public sealed record ReqEntry(string Name, IReadOnlyDictionary<string, string> Fields, string Text, IReadOnlyList<FencedBlock> Blocks)
{
    public string? Field(string key) => Fields.TryGetValue(key, out var value) ? value : null;
}

/// <summary>A <c>## Section</c> of the req file body.</summary>
public sealed record ReqSection(string Name, string Text, IReadOnlyList<ReqEntry> Entries)
{
    /// <summary>The text without HTML comments and whitespace; empty means nothing was written.</summary>
    public string Content => ReqDocument.StripComments(Text).Trim();
}

/// <summary>
/// The structured view of a req file body (skills/forge/reference/req-format.md): sections, entries, fields.
/// Also rewrites the frontmatter phase and the Progress section without touching the rest.
/// </summary>
public static partial class ReqDocument
{
    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex CommentPattern();

    [GeneratedRegex(@"^- ([a-z][a-z0-9-]*):\s?(.*)$")]
    private static partial Regex FieldPattern();

    public static string StripComments(string text) => CommentPattern().Replace(text, string.Empty);

    public static IReadOnlyList<ReqSection> Sections(string body)
    {
        var result = new List<ReqSection>();
        string? name = null;
        var text = new StringBuilder();
        foreach (var line in body.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (name is not null)
                {
                    result.Add(BuildSection(name, text.ToString()));
                }

                name = line[3..].Trim();
                text.Clear();
            }
            else if (name is not null)
            {
                text.Append(line).Append('\n');
            }
        }

        if (name is not null)
        {
            result.Add(BuildSection(name, text.ToString()));
        }

        return result;
    }

    public static ReqSection? Section(string body, string name) =>
        Sections(body).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    private static ReqSection BuildSection(string name, string text)
    {
        var entries = new List<ReqEntry>();
        string? entryName = null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var entryText = new StringBuilder();
        string? lastKey = null;

        void Flush()
        {
            if (entryName is not null)
            {
                entries.Add(new ReqEntry(entryName, new Dictionary<string, string>(fields), entryText.ToString(), []));
            }

            fields.Clear();
            entryText.Clear();
            lastKey = null;
        }

        foreach (var line in StripComments(text).Split('\n'))
        {
            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                Flush();
                entryName = line[4..].Trim();
                continue;
            }

            if (entryName is null)
            {
                continue;
            }

            entryText.Append(line).Append('\n');
            var match = FieldPattern().Match(line.TrimEnd());
            if (match.Success)
            {
                lastKey = match.Groups[1].Value;
                fields[lastKey] = match.Groups[2].Value.Trim();
            }
            else if (lastKey is not null && line.StartsWith("  ", StringComparison.Ordinal) && line.Trim().Length > 0)
            {
                // Continuation lines, such as numbered steps, belong to the last field.
                fields[lastKey] = (fields[lastKey] + "\n" + line.Trim()).Trim();
            }
        }

        Flush();
        return new ReqSection(name, text, entries);
    }

    /// <summary>Returns the file text with the frontmatter key set to the value.</summary>
    public static string SetFrontmatter(string fileText, string key, string value)
    {
        var text = fileText.Replace("\r\n", "\n");
        var end = text.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (!text.StartsWith("---\n", StringComparison.Ordinal) || end < 0)
        {
            throw new InvalidDataException("The req file has no frontmatter.");
        }

        var lines = text[4..end].Split('\n').ToList();
        var index = lines.FindIndex(l => l.StartsWith(key + ":", StringComparison.Ordinal));
        if (index >= 0)
        {
            lines[index] = $"{key}: {value}";
        }
        else
        {
            lines.Add($"{key}: {value}");
        }

        return "---\n" + string.Join("\n", lines) + text[end..];
    }

    /// <summary>Returns the file text with the body of the named section replaced.</summary>
    public static string ReplaceSection(string fileText, string section, string newBody)
    {
        var text = fileText.Replace("\r\n", "\n");
        var heading = $"## {section}\n";
        var start = text.IndexOf(heading, StringComparison.Ordinal);
        var body = newBody.TrimEnd('\n') + "\n";
        if (start < 0)
        {
            return text.TrimEnd('\n') + "\n\n" + heading + "\n" + body;
        }

        var contentStart = start + heading.Length;
        var next = text.IndexOf("\n## ", contentStart, StringComparison.Ordinal);
        var tail = next < 0 ? string.Empty : text[(next + 1)..];
        return text[..contentStart] + "\n" + body + (tail.Length > 0 ? "\n" + tail : string.Empty);
    }
}
