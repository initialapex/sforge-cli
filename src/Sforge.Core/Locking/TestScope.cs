using System.Text;
using System.Text.RegularExpressions;

namespace Sforge.Core.Locking;

/// <summary>
/// Which files are test code for the test lock (P-04). When the <c>testPaths</c> setting is not empty, a file is
/// test code when a pattern matches the file or one of its folders. Otherwise a file inside the folder of a
/// <c>.csproj</c> (the nearest one up the tree) is test code when that project is a test project, and a file
/// outside every project folder is test code when a path segment contains "test" (<see cref="TestLocator.IsTestPath"/>).
/// Paths are relative to the repository root, with forward slashes.
/// </summary>
public sealed partial class TestScope
{
    // Package and SDK names of the .NET test frameworks, and the MSBuild switches that mark a test project.
    [GeneratedRegex(@"Include\s*=\s*""(?:Microsoft\.NET\.Test\.Sdk|xunit|xunit\.v3|NUnit|MSTest|MSTest\.Sdk|MSTest\.TestFramework)""", RegexOptions.IgnoreCase)]
    private static partial Regex FrameworkReference();

    [GeneratedRegex(@"Sdk\s*=\s*""MSTest\.Sdk\b", RegexOptions.IgnoreCase)]
    private static partial Regex MsTestSdk();

    [GeneratedRegex(@"<IsTestProject>\s*true\s*</IsTestProject>|<ProjectSubType>\s*NativeUnitTestProject\s*</ProjectSubType>", RegexOptions.IgnoreCase)]
    private static partial Regex TestProjectProperty();

    private static readonly string[] DirectoryFiles = ["Directory.Build.props", "Directory.Build.targets"];

    private readonly IReadOnlyList<Regex> _patterns;
    private readonly Func<string, IReadOnlyList<string>> _projectsIn;
    private readonly Func<string, string?> _read;
    private readonly Dictionary<string, bool> _testProjects = new(StringComparer.Ordinal);

    private TestScope(IReadOnlyList<string>? testPaths, Func<string, IReadOnlyList<string>> projectsIn, Func<string, string?> read)
    {
        _patterns = (testPaths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(Glob).ToList();
        _projectsIn = projectsIn;
        _read = read;
    }

    /// <summary>True for the MSBuild files the scope reads: project files and <c>Directory.Build.props/targets</c>.</summary>
    public static bool IsMsBuildFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)
            || DirectoryFiles.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The scope of a file list (a commit, the index, or the working tree); <paramref name="msBuildFiles"/> holds
    /// the contents of the list's MSBuild files (<see cref="IsMsBuildFile"/>).
    /// </summary>
    public static TestScope FromFiles(IEnumerable<string> files, IReadOnlyDictionary<string, string?> msBuildFiles, IReadOnlyList<string>? testPaths)
    {
        var projects = files.Select(Normalize)
            .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .GroupBy(Parent, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.ToList(), StringComparer.Ordinal);
        var contents = msBuildFiles.ToDictionary(f => Normalize(f.Key), f => f.Value, StringComparer.Ordinal);
        return new TestScope(testPaths,
            folder => projects.TryGetValue(folder, out var found) ? found : [],
            path => contents.GetValueOrDefault(path));
    }

    /// <summary>The scope of the files on disk under <paramref name="root"/>, for a hook that must not list the repository.</summary>
    public static TestScope OnDisk(string root, IReadOnlyList<string>? testPaths) =>
        new(testPaths,
            folder =>
            {
                var full = Path.Combine(root, folder);
                return Directory.Exists(full)
                    ? Directory.EnumerateFiles(full, "*.csproj").Select(f => Normalize(Path.GetRelativePath(root, f))).ToList()
                    : [];
            },
            path =>
            {
                var full = Path.Combine(root, path);
                return File.Exists(full) ? File.ReadAllText(full) : null;
            });

    /// <summary>True when the file is test code.</summary>
    public bool IsTest(string path)
    {
        var file = Normalize(path);
        if (_patterns.Count > 0)
        {
            return SelfAndFolders(file).Any(p => _patterns.Any(r => r.IsMatch(p)));
        }

        for (var folder = Parent(file); ; folder = Parent(folder))
        {
            var projects = _projectsIn(folder);
            if (projects.Count > 0)
            {
                return projects.Any(IsTestProject);
            }

            if (folder.Length == 0)
            {
                return TestLocator.IsTestPath(file);
            }
        }
    }

    /// <summary>
    /// True when the project file, or a <c>Directory.Build.props/targets</c> in its folder or above, references a
    /// test framework or marks the project as a test project.
    /// </summary>
    public bool IsTestProject(string projectPath)
    {
        var project = Normalize(projectPath);
        if (_testProjects.TryGetValue(project, out var known))
        {
            return known;
        }

        var result = MarksTestProject(_read(project));
        for (var folder = Parent(project); !result; folder = Parent(folder))
        {
            result = DirectoryFiles.Any(name => MarksTestProject(_read(Join(folder, name))));
            if (folder.Length == 0)
            {
                break;
            }
        }

        _testProjects[project] = result;
        return result;
    }

    private static bool MarksTestProject(string? text) =>
        text is not null && (FrameworkReference().IsMatch(text) || MsTestSdk().IsMatch(text) || TestProjectProperty().IsMatch(text));

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized;
    }

    private static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    /// <summary>The path itself, then each of its folders up to the root (the root itself excluded).</summary>
    private static IEnumerable<string> SelfAndFolders(string path)
    {
        for (var current = path; current.Length > 0; current = Parent(current))
        {
            yield return current;
        }
    }

    /// <summary>A glob relative to the repository root: <c>**</c> any folders, <c>*</c> within a name, <c>?</c> one character.</summary>
    private static Regex Glob(string pattern)
    {
        var text = Normalize(pattern.Trim()).Trim('/');
        var regex = new StringBuilder("^");
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '*' when i + 1 < text.Length && text[i + 1] == '*':
                    i++;
                    if (i + 1 < text.Length && text[i + 1] == '/')
                    {
                        i++;
                        regex.Append("(?:.*/)?");
                    }
                    else
                    {
                        regex.Append(".*");
                    }

                    break;
                case '*':
                    regex.Append("[^/]*");
                    break;
                case '?':
                    regex.Append("[^/]");
                    break;
                default:
                    regex.Append(Regex.Escape(text[i].ToString()));
                    break;
            }
        }

        return new Regex(regex.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
