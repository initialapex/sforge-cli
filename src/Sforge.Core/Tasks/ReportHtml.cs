using System.Net;
using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>One element of a report: its tag name, its attributes, and its inner HTML.</summary>
public sealed record HtmlElement(string Tag, IReadOnlyDictionary<string, string> Attributes, string Inner)
{
    /// <summary>The attribute's value: empty for an attribute without a value, null when the element lacks it.</summary>
    public string? Attribute(string name) => Attributes.GetValueOrDefault(name);

    /// <summary>The inner HTML without its tags, decoded and trimmed.</summary>
    public string Text => ReportHtml.TextOf(Inner);
}

/// <summary>
/// A small tag scanner for the marks the CLI reads in a study's report.html (html-check): HTML comments are ignored,
/// and an element's extent is found by counting the open and close tags of its own tag name.
/// </summary>
public static partial class ReportHtml
{
    // An unclosed comment hides the rest of the document, as in a browser.
    [GeneratedRegex(@"<!--.*?(?:-->|\z)", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"<(/?)([a-zA-Z][\w-]*)((?:""[^""]*""|'[^']*'|[^'"">])*)>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"([^\s=/""'>]+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+)))?")]
    private static partial Regex AttributePattern();

    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    public static string WithoutComments(string html) => Comment().Replace(html, string.Empty);

    /// <summary>The elements of <paramref name="html"/> that carry <paramref name="attribute"/>, in document order.</summary>
    public static List<HtmlElement> ElementsWith(string html, string attribute)
    {
        var tags = Tag().Matches(html);
        var result = new List<HtmlElement>();
        for (var i = 0; i < tags.Count; i++)
        {
            var open = tags[i];
            if (IsClose(open))
            {
                continue;
            }

            var attributes = Attributes(open.Groups[3].Value);
            if (!attributes.ContainsKey(attribute))
            {
                continue;
            }

            var name = open.Groups[2].Value;
            var innerStart = open.Index + open.Length;
            var innerEnd = innerStart;
            if (!IsSelfClosing(open) && !VoidElements.Contains(name))
            {
                // An element that is never closed runs to the end of the document.
                innerEnd = html.Length;
                var depth = 1;
                for (var j = i + 1; j < tags.Count; j++)
                {
                    var tag = tags[j];
                    if (!string.Equals(tag.Groups[2].Value, name, StringComparison.OrdinalIgnoreCase) || IsSelfClosing(tag))
                    {
                        continue;
                    }

                    depth += IsClose(tag) ? -1 : 1;
                    if (depth == 0)
                    {
                        innerEnd = tag.Index;
                        break;
                    }
                }
            }

            result.Add(new HtmlElement(name, attributes, html[innerStart..innerEnd]));
        }

        return result;
    }

    internal static string TextOf(string innerHtml) => WebUtility.HtmlDecode(Tag().Replace(innerHtml, string.Empty)).Trim();

    private static bool IsClose(Match tag) => tag.Groups[1].Value == "/";

    private static bool IsSelfClosing(Match tag) => tag.Groups[3].Value.TrimEnd().EndsWith('/');

    private static Dictionary<string, string> Attributes(string text)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributePattern().Matches(text))
        {
            var value = match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Success ? match.Groups[3].Value
                : match.Groups[4].Value;
            attributes.TryAdd(match.Groups[1].Value, WebUtility.HtmlDecode(value));
        }

        return attributes;
    }
}
