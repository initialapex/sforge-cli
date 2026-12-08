using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Locking;
using Sforge.Core.Repo;

namespace Sforge.Core.Versioning;

/// <summary>The state of one copied generator script compared with the bundled script of the same name.</summary>
/// <param name="Name">The file name, such as <c>Update-GitVersion.ps1</c>.</param>
/// <param name="State">current, older, newer, modified, or missing.</param>
/// <param name="Path">The tracked copy, relative to the repository root; null when missing.</param>
public sealed record ScriptState(string Name, string State, string? CopyVersion, string? BundledVersion, string? Path);

/// <summary>The copied release package script compared with the bundled one, and whether to propose it.</summary>
/// <param name="State">none (no tracked copy), current, older, newer, modified, or unchecked (no bundled script).</param>
/// <param name="Path">The tracked copy, relative to the repository root; null when none.</param>
/// <param name="Propose">release-package for an msbuild or esp-idf repository without a package; otherwise null.</param>
public sealed record PackageState(string State, string? CopyVersion, string? BundledVersion, string? Path, string? Propose);

/// <summary>Where a repository's version comes from and what builds it.</summary>
/// <param name="Toolchains">msbuild, esp-idf, firmware: the toolchains whose files are tracked.</param>
/// <param name="Source">files (versionFiles are listed), git-version (the generator scripts are tracked), or none.</param>
/// <param name="Propose">git-version when a toolchain is found and the version has no source; otherwise null.</param>
/// <param name="Package">The release package script (release-package decisions, 2026-12-07).</param>
public sealed record VersionReport(IReadOnlyList<string> Toolchains, string Source, IReadOnlyList<ScriptState> Scripts, string? Propose, PackageState Package);

/// <summary>
/// Inspects how a repository is versioned (git-version decisions, 2026-12-06): the toolchains it builds with, the
/// source of its version, and the copied generator scripts against the ones the plugin ships.
/// </summary>
public static partial class VersionCheck
{
    /// <summary>The script whose presence means the repository takes its version from git tags.</summary>
    public const string GeneratorScript = "Update-GitVersion.ps1";

    /// <summary>The release package script that the release-package skill copies into a project.</summary>
    public const string PackageScript = "New-ReleasePackage.ps1";

    // "sforge-script: <name> <version>", and the earlier markers of the same scripts (ss-workflow copies are 1.0.0).
    [GeneratedRegex(@"(?:sforge|ss-build)-script:\s*\S+\s+(\d+\.\d+\.\d+)")]
    private static partial Regex VersionLine();

    [GeneratedRegex(@"ss-workflow-script:")]
    private static partial Regex WorkflowLine();

    [GeneratedRegex(@"include\s*\([^)]*tools/cmake/project\.cmake", RegexOptions.IgnoreCase)]
    private static partial Regex EspIdfInclude();

    /// <summary>Inspects the files tracked in the worktree at <paramref name="worktree"/>.</summary>
    public static VersionReport Inspect(string worktree, SforgeConfig config, string? bundledScripts, string? packageScripts = null)
    {
        var git = new GitRunner(worktree);
        var listed = git.TryRun("ls-files");
        var files = listed.Success
            ? listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim()).ToList()
            : [];

        var toolchains = DetectToolchains(worktree, files);
        var copies = files.Where(f => IsGeneratorFile(Path.GetFileName(f), bundledScripts)).ToList();
        var hasGenerator = copies.Any(f => Path.GetFileName(f).Equals(GeneratorScript, StringComparison.OrdinalIgnoreCase));

        // Declared version files name the source: a repository may ship the scripts without using them. The
        // scripts are still compared, so a repository that uses both keeps the warning about old copies.
        var source = config.VersionFiles.Count > 0 ? "files"
            : hasGenerator ? "git-version"
            : "none";

        var scripts = hasGenerator && bundledScripts is not null && Directory.Exists(bundledScripts)
            ? CompareScripts(worktree, copies, bundledScripts, toolchains)
            : [];
        var propose = toolchains.Count > 0 && source == "none" ? "git-version" : null;
        return new VersionReport(toolchains, source, scripts, propose, InspectPackage(worktree, files, config, toolchains, packageScripts));
    }

    /// <summary><c>sforge version check</c>.</summary>
    public static Outcome Run(string directory, string? scriptsFolder, string? packageScriptsFolder = null)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var bundled = scriptsFolder ?? DefaultScriptsFolder();
        var report = Inspect(location.WorktreeTop, SforgeConfig.Locate(location), bundled, packageScriptsFolder ?? DefaultPackageScriptsFolder());
        var lines = new List<string>
        {
            "Toolchains: " + (report.Toolchains.Count == 0 ? "none found" : string.Join(", ", report.Toolchains)),
            "Version source: " + report.Source,
        };
        lines.AddRange(report.Scripts.Select(s => $"{s.Name}: {s.State}" +
            (s.CopyVersion is null && s.BundledVersion is null ? string.Empty : $" (copy {s.CopyVersion ?? "-"}, bundled {s.BundledVersion ?? "-"})")));
        var package = report.Package;
        lines.Add($"{PackageScript}: {package.State}" + (package.Path is null ? string.Empty : $" ({package.Path}, copy {package.CopyVersion ?? "-"}, bundled {package.BundledVersion ?? "-"})"));
        lines.AddRange(Warnings(report));
        return Outcome.Ok(string.Join("\n", lines), report);
    }

    /// <summary>The lines that ask the developer to act: no version source, or copied scripts that differ.</summary>
    public static IEnumerable<string> Warnings(VersionReport report)
    {
        if (report.Propose == "git-version")
        {
            yield return $"The version has no source ({string.Join(", ", report.Toolchains)} found): offer to take it from git tags (git-version, a chore task).";
        }

        foreach (var script in report.Scripts)
        {
            switch (script.State)
            {
                case "older":
                    yield return $"{script.Name} is older than the bundled one ({script.CopyVersion} < {script.BundledVersion}): offer a chore task that copies the new version.";
                    break;
                case "modified":
                    yield return $"{script.Name} was changed in this repository; an update would overwrite that change.";
                    break;
                case "missing":
                    yield return $"{script.Name} is missing: the generator needs it next to {GeneratorScript}.";
                    break;
            }
        }

        var package = report.Package;
        if (package.Propose == "release-package")
        {
            yield return $"The project builds binaries ({string.Join(", ", report.Toolchains.Where(IsPackaged))}) and has no package: offer the package script (release-package, a chore task).";
        }

        switch (package.State)
        {
            case "older":
                yield return $"{PackageScript} is older than the bundled one ({package.CopyVersion ?? "no version"} < {package.BundledVersion}): offer a chore task that copies the new version.";
                break;
            case "modified":
                yield return $"{PackageScript} was changed in this repository; an update would overwrite that change.";
                break;
        }
    }

    /// <summary>The scripts the plugin ships: <c>&lt;plugin&gt;/skills/git-version/scripts</c>, next to <c>&lt;plugin&gt;/tools/sforge.exe</c>.</summary>
    public static string? DefaultScriptsFolder() => PluginScriptsFolder("git-version");

    /// <summary>The package script the plugin ships: <c>&lt;plugin&gt;/skills/release-package/scripts</c>.</summary>
    public static string? DefaultPackageScriptsFolder() => PluginScriptsFolder("release-package");

    private static string? PluginScriptsFolder(string skill)
    {
        var exe = Environment.ProcessPath;
        var tools = exe is null ? null : Path.GetDirectoryName(exe);
        var plugin = tools is null ? null : Path.GetDirectoryName(tools);
        var folder = plugin is null ? null : Path.Combine(plugin, "skills", skill, "scripts");
        return folder is not null && Directory.Exists(folder) ? folder : null;
    }

    /// <summary>The configuration the package script reads by default, next to itself.</summary>
    public const string PackageConfig = "package.psd1";

    /// <summary>
    /// The project's package scripts among the tracked files: a <see cref="PackageScript"/> counts only with a tracked
    /// <see cref="PackageConfig"/> in the same folder. Without one it cannot package anything; it is a template, such
    /// as the one sforge itself ships under <c>skills/release-package/scripts</c>.
    /// </summary>
    public static List<string> ProjectPackageScripts(IReadOnlyCollection<string> trackedFiles)
    {
        var configs = trackedFiles
            .Where(f => Path.GetFileName(f).Equals(PackageConfig, StringComparison.OrdinalIgnoreCase))
            .Select(FolderOf)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return trackedFiles
            .Where(f => Path.GetFileName(f).Equals(PackageScript, StringComparison.OrdinalIgnoreCase) && configs.Contains(FolderOf(f)))
            .ToList();

        static string FolderOf(string file) => Path.GetDirectoryName(file.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty;
    }

    /// <summary>Toolchains whose builds ship as a package that the script can make (setup-propose, 2026-12-07).</summary>
    private static bool IsPackaged(string toolchain) => toolchain is "msbuild" or "esp-idf";

    private static PackageState InspectPackage(string worktree, List<string> files, SforgeConfig config, IReadOnlyCollection<string> toolchains, string? packageScripts)
    {
        var copy = ProjectPackageScripts(files).FirstOrDefault();
        if (copy is null)
        {
            var propose = string.IsNullOrWhiteSpace(config.PackageCommand) && toolchains.Any(IsPackaged) ? "release-package" : null;
            return new PackageState("none", null, null, null, propose);
        }

        var copyText = File.ReadAllText(Path.Combine(worktree, copy));
        var copyVersion = ScriptVersion(copyText);
        var bundled = packageScripts is null ? null : Path.Combine(packageScripts, PackageScript);
        if (bundled is null || !File.Exists(bundled))
        {
            return new PackageState("unchecked", copyVersion, null, copy, null);
        }

        var bundledText = File.ReadAllText(bundled);
        var bundledVersion = ScriptVersion(bundledText);
        return new PackageState(CompareCopy(copyText, copyVersion, bundledText, bundledVersion), copyVersion, bundledVersion, copy, null);
    }

    /// <summary>older, newer, current, or modified: the version line first, then the content.</summary>
    private static string CompareCopy(string copyText, string? copyVersion, string bundledText, string? bundledVersion)
    {
        var order = CompareVersions(copyVersion, bundledVersion);
        return order < 0 ? "older"
            : order > 0 ? "newer"
            : Normalize(copyText) == Normalize(bundledText) ? "current"
            : "modified";
    }

    private static List<string> DetectToolchains(string worktree, List<string> files)
    {
        // A test project does not build the product, so it does not need a version.
        var msBuildFiles = files.Where(TestScope.IsMsBuildFile).ToDictionary(f => f, f => ReadOrNull(Path.Combine(worktree, f)), StringComparer.Ordinal);
        var scope = TestScope.FromFiles(files, msBuildFiles, null);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".csproj" or ".vcxproj":
                    if (!scope.IsTestProject(file))
                    {
                        found.Add("msbuild");
                    }

                    break;
                case ".uvprojx" or ".uvproj" or ".ioc" or ".ewp":
                    found.Add("firmware");
                    break;
            }

            if (name.Equals("prj.conf", StringComparison.OrdinalIgnoreCase))
            {
                found.Add("firmware");
            }
            else if (name.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) && IsEspIdfProject(Path.Combine(worktree, file)))
            {
                found.Add("esp-idf");
            }
        }

        return [.. found];
    }

    private static string? ReadOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool IsEspIdfProject(string cmakeLists)
    {
        try
        {
            return File.Exists(cmakeLists) && EspIdfInclude().IsMatch(File.ReadAllText(cmakeLists));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsGeneratorFile(string name, string? bundledScripts)
    {
        if (name.Equals(GeneratorScript, StringComparison.OrdinalIgnoreCase) || name.Equals("GitVersion.targets", StringComparison.OrdinalIgnoreCase)
            || name.Equals("GitVersion.cmake", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return bundledScripts is not null && File.Exists(Path.Combine(bundledScripts, name));
    }

    /// <summary>
    /// The bundled files a repository needs next to the generator: the MSBuild targets for msbuild, the CMake
    /// helper for esp-idf. Firmware built by an IDE runs the script alone from a pre-build step.
    /// </summary>
    private static bool IsRequired(string name, IReadOnlyCollection<string> toolchains) =>
        name.Equals(GeneratorScript, StringComparison.OrdinalIgnoreCase)
        || (name.Equals("GitVersion.targets", StringComparison.OrdinalIgnoreCase) && toolchains.Contains("msbuild"))
        || (name.Equals("GitVersion.cmake", StringComparison.OrdinalIgnoreCase) && toolchains.Contains("esp-idf"));

    private static List<ScriptState> CompareScripts(string worktree, List<string> copies, string bundledScripts, IReadOnlyCollection<string> toolchains)
    {
        var states = new List<ScriptState>();
        foreach (var bundled in Directory.EnumerateFiles(bundledScripts).OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(bundled);
            var bundledText = File.ReadAllText(bundled);
            var bundledVersion = ScriptVersion(bundledText);
            var copy = copies.FirstOrDefault(c => Path.GetFileName(c).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (copy is null)
            {
                // A bundled file this repository's toolchains do not use is not reported.
                if (IsRequired(name, toolchains))
                {
                    states.Add(new ScriptState(name, "missing", null, bundledVersion, null));
                }

                continue;
            }

            var copyText = File.ReadAllText(Path.Combine(worktree, copy));
            var copyVersion = ScriptVersion(copyText);
            var state = CompareCopy(copyText, copyVersion, bundledText, bundledVersion);
            states.Add(new ScriptState(name, state, copyVersion, bundledVersion, copy));
        }

        return states;
    }

    private static string? ScriptVersion(string text)
    {
        var match = VersionLine().Match(text);
        return match.Success ? match.Groups[1].Value : WorkflowLine().IsMatch(text) ? "1.0.0" : null;
    }

    /// <summary>A script without a version line counts as older than any versioned one.</summary>
    private static int CompareVersions(string? a, string? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null ? 0 : a is null ? -1 : 1;
        }

        return Version.Parse(a).CompareTo(Version.Parse(b));
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
}
