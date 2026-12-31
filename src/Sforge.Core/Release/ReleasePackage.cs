using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;
using Sforge.Core.Versioning;

namespace Sforge.Core.Release;

/// <summary>One zip that a package command wrote, with its SHA256 (lowercase hex).</summary>
public sealed record PackageFile(string Path, string Sha256);

/// <summary>The packages of one commit, kept in the workshop: release finish names them as the trial package.</summary>
public sealed record PackageRecord(string Commit, string Version, IReadOnlyList<PackageFile> Packages);

public static partial class ReleaseService
{
    /// <summary>The record <c>release package</c> writes into the workshop's local folder.</summary>
    public const string PackageRecordFile = "packages.json";

    private const string PackageLinePrefix = "Package: ";

    private const string NoPackageCommand =
        $"neither packageCommand in {SforgeConfig.FileName} nor a tracked {VersionCheck.PackageScript} with its {VersionCheck.PackageConfig}";

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$")]
    private static partial Regex PackageVersionPattern();

    // The version tags the package script and the generator read: vX.Y.Z, vX.Y.Z-rc1, and the older vX.Y.Z-rc.1.
    [GeneratedRegex(@"^v(\d+)\.(\d+)\.(\d+)(?:-(alpha|beta|rc)\.?([1-9][0-9]*))?$")]
    private static partial Regex VersionTag();

    private static readonly JsonSerializerOptions RecordJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>
    /// <c>release package</c>: runs the package command on a clean tree and reports each zip with its SHA256
    /// (release-package decisions, 2026-12-07). Until HEAD carries the tag of the version it is a trial: a version read
    /// from the tags is wrong there, and <c>release finish</c> makes the packages of the release.
    /// </summary>
    public static Outcome Package(string directory, string? version)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var top = location.WorktreeTop;
        var git = new GitRunner(top);
        var config = SforgeConfig.Locate(location);

        var (resolved, versionError) = PackageVersion(git, version);
        if (resolved is null)
        {
            return Outcome.Error(versionError!);
        }

        if (resolved.Contains('-', StringComparison.Ordinal) && !config.AllowsPreReleases)
        {
            return Outcome.Error($"No package of {resolved}: {ReleasePlan.PreReleasesForbidden}");
        }

        if (git.Run("status", "--porcelain", "--untracked-files=no").Output.Length > 0)
        {
            return Outcome.Error("The worktree has uncommitted changes in tracked files: a package is made from a commit. Commit them first.");
        }

        var (packages, packageError) = RunPackage(git, config, resolved);
        if (packageError is not null)
        {
            return Outcome.Error(packageError);
        }

        if (packages.Count == 0)
        {
            return Outcome.Ok($"No package: {NoPackageCommand}. The release has no package.", new { version = resolved, packages });
        }

        var commit = git.Run("rev-parse", "HEAD").Output.Trim();
        var workshop = new Workshop(top);
        if (workshop.IsWorkshop)
        {
            File.WriteAllText(Path.Combine(workshop.LocalFolder, PackageRecordFile),
                JsonSerializer.Serialize(new PackageRecord(commit, resolved, packages), RecordJson) + "\n");
        }

        var tagged = git.TryRun("tag", "--points-at", "HEAD").Output.Split('\n').Any(t => t.Trim() == $"v{resolved}");
        var trial = tagged
            ? string.Empty
            : $"\nThis is a trial, not to be published: HEAD does not carry the tag v{resolved}. sforge release finish makes the packages of the release from its tag.";
        return Outcome.Ok($"Packages of v{resolved} at {commit[..7]}:\n{Describe(packages)}{trial}",
            new { version = resolved, commit, packages });
    }

    private static string Describe(IReadOnlyList<PackageFile> packages) =>
        string.Join("\n", packages.Select(p => $"- {Path.GetFileName(p.Path)} {p.Sha256}\n  {p.Path}"));

    /// <summary>Runs the package command in the checkout of <paramref name="git"/>. No package and no error: there is no command.</summary>
    private static (IReadOnlyList<PackageFile> Packages, string? Error) RunPackage(GitRunner git, SforgeConfig config, string version)
    {
        var top = git.WorkingDirectory;
        var command = PackageCommand(git, config, top, version);
        if (command.Error is not null)
        {
            return ([], command.Error);
        }

        if (command.Start is null)
        {
            return ([], null);
        }

        command.Start.Environment["SFORGE_VERSION"] = version;
        var (exitCode, output) = RunProcess(command.Start);
        if (exitCode != 0)
        {
            return ([], $"The package command ({command.Display}) failed with exit code {exitCode}:\n{Tail(output)}");
        }

        var paths = output.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.StartsWith(PackageLinePrefix, StringComparison.Ordinal))
            .Select(l => Path.GetFullPath(Path.Combine(top, l[PackageLinePrefix.Length..].Trim())))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            return ([], $"The package command ({command.Display}) printed no \"{PackageLinePrefix}<path>\" line, so its packages are unknown:\n{Tail(output)}");
        }

        var problems = new List<string>();
        foreach (var path in paths)
        {
            if (!File.Exists(path))
            {
                problems.Add($"{path} does not exist.");
            }
            else if (!Path.GetFileName(path).Contains($"-v{version}", StringComparison.Ordinal))
            {
                problems.Add($"{Path.GetFileName(path)} does not carry -v{version} in its name.");
            }
        }

        if (problems.Count > 0)
        {
            return ([], "The packages do not match the release:\n- " + string.Join("\n- ", problems));
        }

        return (paths.Select(p => new PackageFile(p, Sha256Of(p))).ToList(), null);
    }

    /// <summary>
    /// Packages a clean checkout of <paramref name="tag"/> and copies the zips to <c>.sforge/packages/&lt;tag&gt;</c> of
    /// the main checkout, where they outlive the workshop.
    /// </summary>
    private static (IReadOnlyList<PackageFile> Packages, string? Error) PackageTag(string root, string tag)
    {
        IReadOnlyList<PackageFile> packages = [];
        var error = WithTemporaryCheckout(new GitRunner(root), ["--detach"], $"refs/tags/{tag}", checkout =>
        {
            var top = checkout.WorkingDirectory;
            if (File.Exists(Path.Combine(top, ".gitmodules")))
            {
                var submodules = checkout.TryRun("submodule", "update", "--init", "--recursive");
                if (!submodules.Success)
                {
                    return $"The submodules of {tag} could not be checked out: {submodules.StdErr.Trim()}";
                }
            }

            var (made, failure) = RunPackage(checkout, SforgeConfig.Locate(new RepoLocation(root, top)), tag[1..]);
            if (failure is not null || made.Count == 0)
            {
                return failure;
            }

            var sameName = made.GroupBy(p => Path.GetFileName(p.Path), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (sameName is not null)
            {
                return $"Several packages have the file name {sameName.Key}:\n- " + string.Join("\n- ", sameName.Select(p => p.Path));
            }

            var folder = Path.Combine(root, ".sforge", "packages", tag);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.CreateDirectory(folder);
            var kept = new List<PackageFile>();
            foreach (var package in made)
            {
                var copy = Path.Combine(folder, Path.GetFileName(package.Path));
                File.Copy(package.Path, copy);
                kept.Add(new PackageFile(copy, Sha256Of(copy)));
            }

            packages = kept;
            return null;
        });
        return (packages, error);
    }

    /// <summary>The packages recorded in a workshop, or null when none were made there.</summary>
    internal static PackageRecord? LoadPackages(Workshop workshop)
    {
        var path = Path.Combine(workshop.LocalFolder, PackageRecordFile);
        return File.Exists(path) ? JsonSerializer.Deserialize<PackageRecord>(File.ReadAllText(path), RecordJson) : null;
    }

    /// <summary>--version, else the release or hotfix branch, else the highest version tag on HEAD.</summary>
    private static (string? Version, string? Error) PackageVersion(GitRunner git, string? given)
    {
        if (given is not null)
        {
            var trimmed = given.TrimStart('v');
            return PackageVersionPattern().IsMatch(trimmed)
                ? (trimmed, null)
                : (null, $"{given} is not a version such as 1.2.0 or 1.2.0-rc1.");
        }

        var branch = ReleaseBranch().Match(git.CurrentBranch() ?? string.Empty);
        if (branch.Success)
        {
            return (branch.Groups[2].Value, null);
        }

        var best = git.TryRun("tag", "--points-at", "HEAD").Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => VersionTag().Match(t.Trim()))
            .Where(m => m.Success)
            .OrderByDescending(TagKey, StringComparer.Ordinal)
            .FirstOrDefault();
        return best is not null
            ? (best.Value[1..], null)
            : (null, "No version to package: HEAD is not on a release or hotfix branch and has no version tag. Pass --version X.Y.Z.");
    }

    /// <summary>Sorts like the version: X, Y, Z, then alpha, beta, rc, final, then the pre-release number.</summary>
    private static string TagKey(Match m)
    {
        var stage = m.Groups[4].Value switch { "alpha" => 1, "beta" => 2, "rc" => 3, _ => 4 };
        var number = m.Groups[5].Success ? int.Parse(m.Groups[5].Value) : 0;
        return $"{int.Parse(m.Groups[1].Value):D6}{int.Parse(m.Groups[2].Value):D6}{int.Parse(m.Groups[3].Value):D6}{stage}{number:D6}";
    }

    private sealed record PackageStart(ProcessStartInfo? Start, string Display, string? Error);

    /// <summary>packageCommand through cmd.exe, else the one tracked package script, else nothing.</summary>
    private static PackageStart PackageCommand(GitRunner git, SforgeConfig config, string top, string version)
    {
        if (!string.IsNullOrWhiteSpace(config.PackageCommand))
        {
            // Arguments as one string: /s keeps the command's own quotes intact.
            var shell = new ProcessStartInfo("cmd.exe") { Arguments = $"/d /s /c \"{config.PackageCommand}\"" };
            return new PackageStart(Prepare(shell, top), config.PackageCommand, null);
        }

        var scripts = VersionCheck.ProjectPackageScripts(git.TryRun("ls-files").Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToList());
        if (scripts.Count == 0)
        {
            return new PackageStart(null, string.Empty, null);
        }

        if (scripts.Count > 1)
        {
            return new PackageStart(null, string.Empty,
                $"Several {VersionCheck.PackageScript} are tracked ({string.Join(", ", scripts)}): set packageCommand in {SforgeConfig.FileName} to the one that packages the release.");
        }

        var script = Path.GetFullPath(Path.Combine(top, scripts[0]));
        var powershell = new ProcessStartInfo("powershell.exe");
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-Version", version })
        {
            powershell.ArgumentList.Add(argument);
        }

        return new PackageStart(Prepare(powershell, top), scripts[0], null);
    }

    private static ProcessStartInfo Prepare(ProcessStartInfo info, string workingDirectory)
    {
        info.WorkingDirectory = workingDirectory;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        return info;
    }

    /// <summary>Runs to the end (a package may take a while) and returns the exit code with stdout and stderr.</summary>
    private static (int ExitCode, string Output) RunProcess(ProcessStartInfo info)
    {
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start " + info.FileName);
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); } } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (output) { output.AppendLine(e.Data); } } };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        lock (output)
        {
            return (process.ExitCode, output.ToString());
        }
    }

    private static string Tail(string output)
    {
        var lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        return string.Join("\n", lines.TakeLast(20));
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
