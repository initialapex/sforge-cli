using System.Text;
using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>A fenced block of an entry; <see cref="Content"/> is the text between the fence lines, without its last line break.</summary>
public sealed record FencedBlock(string Language, string Content)
{
    public bool IsMermaid => Language == "mermaid";
}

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
/// The structured view of a req file body (skills/forge/reference/req-format.md): sections, entries, fields, and
/// fenced blocks. A fence opens with ``` at column 0 and closes at the next line that is only ``` at column 0; nothing in
/// it is a heading, a field, or a comment. Without that line, or with another opening fence before it, it is plain text.
/// Also rewrites the frontmatter phase and the Progress section without touching the rest.
/// </summary>
public static partial class ReqDocument
{
    /// <summary>
    /// A section heading, a comment, or a fence, whichever starts first. A comment never reaches across a section heading.
    /// </summary>
    [GeneratedRegex(
        @"^## (?<heading>[^\n]*)" +
        @"|(?<comment><!--(?:(?!\n## ).)*?-->)" +
        @"|(?<fence>^```[ \t]*(?<language>[^\s`]*)[^`\n]*\n(?<content>(?:(?!```)[^\n]*\n)*)```[ \t]*$)",
        RegexOptions.Singleline | RegexOptions.Multiline)]
    private static partial Regex MarkPattern();

    [GeneratedRegex(@"^- ([a-z][a-z0-9-]*):\s?(.*)$")]
    private static partial Regex FieldPattern();

    public static string StripComments(string text) =>
        MarkPattern().Replace(text, m => m.Groups["comment"].Success ? string.Empty : m.Value);

    private static List<Match> Marks(string text, string group) =>
        MarkPattern().Matches(text).Where(m => m.Groups[group].Success).ToList();

    public static IReadOnlyList<ReqSection> Sections(string body)
    {
        // With a line break at the end, every heading line has one.
        var text = body.Replace("\r\n", "\n") + "\n";
        var headings = Marks(text, "heading");
        return headings.Select((heading, i) =>
        {
            var end = i + 1 < headings.Count ? headings[i + 1].Index : text.Length;
            return BuildSection(heading.Groups["heading"].Value.Trim(), text[(heading.Index + heading.Length + 1)..end]);
        }).ToList();
    }

    public static ReqSection? Section(string body, string name) =>
        Sections(body).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The lines of a section without its comments; a fence is one line, with its block.</summary>
    private static IEnumerable<(string Line, FencedBlock? Block)> Lines(string text)
    {
        var position = 0;
        foreach (var fence in Marks(text, "fence"))
        {
            // The text before a fence ends with a line break, so the last part of the split is no line.
            foreach (var line in StripComments(text[position..fence.Index]).Split('\n').SkipLast(1))
            {
                yield return (line, null);
            }

            var content = fence.Groups["content"].Value;
            yield return (fence.Value, new FencedBlock(fence.Groups["language"].Value, content.Length > 0 ? content[..^1] : content));
            position = fence.Index + fence.Length + 1;
        }

        foreach (var line in StripComments(text[position..]).Split('\n'))
        {
            yield return (line, null);
        }
    }

    private static ReqSection BuildSection(string name, string text)
    {
        var entries = new List<ReqEntry>();
        string? entryName = null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var blocks = new List<FencedBlock>();
        var entryText = new StringBuilder();
        string? lastKey = null;

        void Flush()
        {
            if (entryName is not null)
            {
                entries.Add(new ReqEntry(entryName, new Dictionary<string, string>(fields), entryText.ToString(), [.. blocks]));
            }

            fields.Clear();
            blocks.Clear();
            entryText.Clear();
            lastKey = null;
        }

        foreach (var (line, block) in Lines(text))
        {
            if (block is null && line.StartsWith("### ", StringComparison.Ordinal))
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
            if (block is not null)
            {
                blocks.Add(block);
                continue;
            }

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
        var headings = Marks(text, "heading");
        var index = headings.FindIndex(h => string.CompareOrdinal(text, h.Index, heading, 0, heading.Length) == 0);
        var body = newBody.TrimEnd('\n') + "\n";
        if (index < 0)
        {
            return text.TrimEnd('\n') + "\n\n" + heading + "\n" + body;
        }

        var tail = index + 1 < headings.Count ? text[headings[index + 1].Index..] : string.Empty;
        return text[..(headings[index].Index + heading.Length)] + "\n" + body + (tail.Length > 0 ? "\n" + tail : string.Empty);
    }
}
