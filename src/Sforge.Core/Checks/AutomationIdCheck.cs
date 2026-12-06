using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Sforge.Core.Git;
using Sforge.Core.Repo;

namespace Sforge.Core.Checks;

/// <summary>An operable XAML control without a stable UI Automation id.</summary>
public sealed record AutomationIdProblem(string Path, int Line, string Control);

/// <summary>
/// <c>sforge check automation-id</c> (T4-4): operable WPF controls need a stable handle for the verify
/// tools, either <c>AutomationProperties.AutomationId</c> or <c>x:Name</c> (WPF uses the name when no id is
/// set). Controls inside templates and styles are skipped: they repeat per item. In an existing project only
/// the changed lines are checked.
/// </summary>
public static partial class AutomationIdCheck
{
    public static IReadOnlySet<string> OperableControls { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "Button", "ToggleButton", "RepeatButton", "CheckBox", "RadioButton", "TextBox", "PasswordBox",
        "RichTextBox", "ComboBox", "ListBox", "ListView", "DataGrid", "TreeView", "TabControl", "TabItem",
        "Slider", "MenuItem", "DatePicker", "Calendar", "Expander", "ScrollBar",
    };

    private static readonly HashSet<string> TemplateParents = new(StringComparer.Ordinal)
    {
        "DataTemplate", "ControlTemplate", "HierarchicalDataTemplate", "ItemsPanelTemplate", "Style", "Setter",
    };

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@", RegexOptions.Multiline)]
    private static partial Regex HunkHeader();

    /// <summary>Problems in one XAML document; <paramref name="lines"/> limits them to those lines (null: all).</summary>
    public static List<AutomationIdProblem> Check(string path, string xaml, IReadOnlySet<int>? lines = null)
    {
        XDocument document;
        try
        {
            document = XDocument.Parse(xaml, LoadOptions.SetLineInfo);
        }
        catch (XmlException)
        {
            return [];
        }

        var problems = new List<AutomationIdProblem>();
        foreach (var element in document.Descendants())
        {
            var name = element.Name.LocalName;
            if (!OperableControls.Contains(name) || element.Ancestors().Any(a => TemplateParents.Contains(a.Name.LocalName)))
            {
                continue;
            }

            var hasId = element.Attributes().Any(a =>
                a.Name.LocalName is "AutomationProperties.AutomationId" or "Name"
                && !string.IsNullOrWhiteSpace(a.Value));
            var line = ((IXmlLineInfo)element).LineNumber;
            if (!hasId && (lines is null || lines.Contains(line)))
            {
                problems.Add(new AutomationIdProblem(path, line, name));
            }
        }

        return problems;
    }

    /// <summary>Added or changed line numbers of a file in a unified diff with zero context.</summary>
    public static HashSet<int> ChangedLines(string diff)
    {
        var lines = new HashSet<int>();
        foreach (Match hunk in HunkHeader().Matches(diff))
        {
            var start = int.Parse(hunk.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var count = hunk.Groups[2].Success ? int.Parse(hunk.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
            for (var i = 0; i < count; i++)
            {
                lines.Add(start + i);
            }
        }

        return lines;
    }

    /// <summary>
    /// Checks the XAML files changed since <paramref name="baseRef"/> (committed and uncommitted), only on their
    /// changed lines; with <paramref name="all"/>, every line of every tracked XAML file.
    /// </summary>
    public static Outcome Run(string directory, string? baseRef, bool all)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var git = new GitRunner(location.WorktreeTop);
        var problems = new List<AutomationIdProblem>();
        var files = git.Run("ls-files", "--cached", "--others", "--exclude-standard", "*.xaml").Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim()).ToList();
        var mergeBase = all ? null : MergeBase(git, location, baseRef);
        foreach (var file in files)
        {
            var full = Path.Combine(location.WorktreeTop, file);
            if (!File.Exists(full))
            {
                continue;
            }

            HashSet<int>? lines = null;
            if (!all)
            {
                var tracked = mergeBase is not null && git.TryRun("cat-file", "-e", $"{mergeBase}:{file}").Success;
                if (tracked)
                {
                    lines = ChangedLines(git.Run("diff", "-U0", mergeBase!, "--", file).StdOut);
                    if (lines.Count == 0)
                    {
                        continue;
                    }
                }
            }

            problems.AddRange(Check(file, File.ReadAllText(full), lines));
        }

        return problems.Count == 0
            ? Outcome.Ok(all ? $"Every operable control in {files.Count} XAML file(s) has an AutomationId." : "No changed control lacks an AutomationId.",
                new { problems })
            : Outcome.Error(Describe(problems), new { problems });
    }

    private static string? MergeBase(GitRunner git, RepoLocation location, string? baseRef)
    {
        var reference = baseRef ?? Config.SforgeConfig.Locate(location.MainRoot).BaseBranch;
        var result = git.TryRun("merge-base", reference, "HEAD");
        return result.Success ? result.Output : null;
    }

    public static string Describe(IReadOnlyList<AutomationIdProblem> problems) =>
        "Operable controls without a stable UI Automation id (add AutomationProperties.AutomationId, or x:Name):\n- "
        + string.Join("\n- ", problems.Select(p => $"{p.Path}:{p.Line} <{p.Control}>"));

    /// <summary>
    /// PostToolUse for Edit and Write on a .xaml file: checks the file's changed lines against HEAD and, on a
    /// problem, returns hook output that hands the problems back to the agent. Null when all is well.
    /// </summary>
    public static string? AfterEdit(string inputJson)
    {
        try
        {
            var input = JsonNode.Parse(inputJson);
            var file = input?["tool_input"]?["file_path"]?.GetValue<string>();
            if (file is null || !file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
            {
                return null;
            }

            var location = RepoLocation.Find(Path.GetDirectoryName(file)!);
            if (location is null)
            {
                return null;
            }

            var git = new GitRunner(location.WorktreeTop);
            var relative = Path.GetRelativePath(location.WorktreeTop, file).Replace('\\', '/');
            var tracked = git.TryRun("cat-file", "-e", $"HEAD:{relative}").Success;
            var lines = tracked ? ChangedLines(git.Run("diff", "-U0", "HEAD", "--", relative).StdOut) : null;
            var problems = Check(relative, File.ReadAllText(file), lines);
            if (problems.Count == 0)
            {
                return null;
            }

            return new JsonObject
            {
                ["decision"] = "block",
                ["reason"] = "sforge: " + Describe(problems),
            }.ToJsonString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
