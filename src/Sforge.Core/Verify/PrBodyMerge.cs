using System.Text.RegularExpressions;

namespace Sforge.Core.Verify;

/// <summary>
/// Merges a freshly generated PR body into the one already on disk, so a rerun of <c>sforge pr body</c>
/// regenerates Why and Verification and keeps what the agent or the developer wrote.
/// </summary>
internal static partial class PrBodyMerge
{
    private static readonly string[] Regenerated = ["Why", "Verification"];
    private static readonly string[] KeptWhenFilled = ["What changed", "Tradeoffs", "Blast Radius"];

    public static string Merge(string existing, string generated)
    {
        var (preamble, sections) = Split(existing.ReplaceLineEndings("\n"));
        var (_, fresh) = Split(generated);
        string Fresh(string heading) => fresh.First(s => s.Heading == heading).Text;

        // Sections sforge does not generate, and filled ones, stay as they are and in their place.
        var merged = sections
            .Select(s => Regenerated.Contains(s.Heading) || (KeptWhenFilled.Contains(s.Heading) && !IsFilled(s.Text))
                ? Fresh(s.Heading)
                : s.Text)
            .ToList();

        // A deleted What changed, Tradeoffs, or Blast Radius stays deleted; Why and Verification always come back.
        if (!sections.Any(s => s.Heading == "Why"))
        {
            merged.Insert(0, Fresh("Why"));
        }

        if (!sections.Any(s => s.Heading == "Verification"))
        {
            merged.Add(Fresh("Verification"));
        }

        var parts = string.IsNullOrWhiteSpace(preamble) ? merged : merged.Prepend(preamble);
        return string.Join("\n\n", parts.Select(p => p.TrimEnd())) + "\n";
    }

    /// <summary>A section is filled when anything but its heading, sforge comments, and whitespace is left.</summary>
    private static bool IsFilled(string section)
    {
        var newline = section.IndexOf('\n', StringComparison.Ordinal);
        var content = newline < 0 ? string.Empty : section[(newline + 1)..];
        return !string.IsNullOrWhiteSpace(SforgeComment().Replace(content, string.Empty));
    }

    /// <summary>Splits the text into what comes before the first <c>## </c> heading and the sections from each heading on.</summary>
    private static (string Preamble, List<(string Heading, string Text)> Sections) Split(string text)
    {
        var headings = Heading().Matches(text);
        var sections = new List<(string, string)>();
        for (var i = 0; i < headings.Count; i++)
        {
            var end = i + 1 < headings.Count ? headings[i + 1].Index : text.Length;
            sections.Add((headings[i].Groups[1].Value.Trim(), text[headings[i].Index..end]));
        }

        return (headings.Count == 0 ? text : text[..headings[0].Index], sections);
    }

    [GeneratedRegex(@"^## (.+)$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"<!--\s*sforge:.*?-->", RegexOptions.Singleline)]
    private static partial Regex SforgeComment();
}
