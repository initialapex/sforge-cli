using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;
using Sforge.Core.Versioning;

namespace Sforge.Core.Setup;

/// <summary>Options of <c>sforge setup</c>. <paramref name="GlabStatus"/> replaces running glab, for tests.</summary>
public sealed record SetupOptions(
    string Directory,
    string? ExecutablePath,
    bool ReplaceHooksPath,
    Func<string?>? GlabStatus = null,
    DateTimeOffset? Now = null);

/// <summary>
/// Deploys sforge into a repository (T0-4b, T7-4). Machine-local settings (git hooks, hooks path,
/// executable path, local excludes) take effect at once. The shared files (<c>.sforge.json</c> and the
/// <c>.gitignore</c> entries) reach the base branch through a <c>chore/sforge-setup</c> workshop and its
/// merge request, never by a direct commit. Every step converges when run again.
/// </summary>
public static class SetupService
{
    public const string GitignoreHeader = "# sforge: local task worktrees and workshop files (never committed)";
    public const string SetupName = "sforge-setup";
    public const string SetupBranch = "chore/" + SetupName;

    public static IReadOnlyList<string> GitignoreEntries { get; } =
        ["/.claude/worktrees/", Workshop.LocalFolderName + "/"];

    public static Outcome Run(SetupOptions options)
    {
        var location = RepoLocation.Find(options.Directory);
        if (location is null)
        {
            return Outcome.Error($"{options.Directory} is not inside a git repository.");
        }

        var root = location.MainRoot;
        var git = new GitRunner(root);
        var actions = new List<string>();
        var warnings = new List<string>();

        // 1. Hooks path: checked first so a conflict changes nothing.
        var hooksFolder = GitHookScripts.FolderFor(git);
        var hooksTarget = hooksFolder.Replace('\\', '/');
        var current = git.TryRun("config", "--local", "--get", "core.hooksPath") is { Success: true } r ? r.Output : null;
        var ours = current is not null && IsOurHooksPath(current, hooksTarget, root);
        if (current is not null && !ours && !options.ReplaceHooksPath)
        {
            return Outcome.NeedsConfirmation(
                $"core.hooksPath is already set to '{current}'. Git runs only one hooks folder, so sforge would replace it. " +
                "Ask the developer; run setup again with --replace-hooks-path to replace it.",
                new { currentHooksPath = current });
        }

        // 2. Machine-local git hooks inside the git folder: shared by every worktree, never committed.
        Directory.CreateDirectory(hooksFolder);
        foreach (var name in GitHookScripts.Names)
        {
            var path = Path.Combine(hooksFolder, name);
            var content = GitHookScripts.For(name);
            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                File.WriteAllText(path, content);
                actions.Add($"wrote the {name} hook");
            }
        }

        if (current is null || !string.Equals(current.Replace('\\', '/').TrimEnd('/'), hooksTarget, StringComparison.OrdinalIgnoreCase))
        {
            git.Run("config", "--local", "core.hooksPath", hooksTarget);
            actions.Add($"set core.hooksPath to {hooksTarget}" + (current is null ? string.Empty : $" (was '{current}')"));
        }

        // 3. Where this machine's git hooks find the executable.
        if (!string.IsNullOrEmpty(options.ExecutablePath))
        {
            var exe = options.ExecutablePath.Replace('\\', '/');
            var stored = git.TryRun("config", "--local", "--get", "sforge.exe");
            if (!stored.Success || stored.Output != exe)
            {
                git.Run("config", "--local", "sforge.exe", exe);
                actions.Add($"set sforge.exe to {exe}");
            }
        }

        // 4. Task worktrees stay out of git status here even before the shared .gitignore is merged.
        if (EnsureLocalExclude(git))
        {
            actions.Add("excluded /.claude/worktrees/ in .git/info/exclude");
        }

        // 5. Shared files: already on the base branch, already waiting in the setup workshop, or start that workshop.
        object? workshopData = null;
        if (SforgeConfig.InRepository(root))
        {
            actions.Add($"{SforgeConfig.FileName} is already in the repository: only this machine's settings were updated");
        }
        else if (SforgeConfig.SetupWorkshop(root) is { } pending)
        {
            actions.Add($"the setup workshop {pending} is waiting for its merge request");
            workshopData = new { worktree = pending, branch = SetupBranch, created = false };
        }
        else
        {
            var created = StartSetupWorkshop(root, git, options, out var error);
            if (created is null)
            {
                warnings.Add(error!);
            }
            else
            {
                actions.Add($"committed {SforgeConfig.FileName} and .gitignore on {SetupBranch} in {created}: open its merge request");
                workshopData = new { worktree = created, branch = SetupBranch, created = true };
            }
        }

        var settings = SforgeConfig.Locate(root);
        if (settings.Platform == "unknown")
        {
            var host = PlatformDetector.HostOf(git.TryRun("remote", "get-url", settings.Remote).Output);
            warnings.Add($"cannot tell whether {host} is GitHub or GitLab (glab is not logged in to it): ask the developer and set \"platform\" in {SforgeConfig.FileName} to github, gitlab, or none");
        }

        var message = $"sforge setup in {root}:\n- " + string.Join("\n- ", actions);
        if (warnings.Count > 0)
        {
            message += "\nWarnings:\n- " + string.Join("\n- ", warnings);
        }

        // How the repository is versioned; a toolchain without a version source gets the git-version proposal.
        var versioning = VersionCheck.Inspect(root, settings, null, VersionCheck.DefaultPackageScriptsFolder());
        if (versioning.Propose is not null)
        {
            message += $"\nVersioning: {string.Join(", ", versioning.Toolchains)} found and the version has no source: " +
                       "propose taking it from git tags (git-version) as a chore task.";
        }

        if (versioning.Package.Propose is not null)
        {
            message += $"\nPackage: the project builds binaries and has no package script: propose the release package script (release-package) as a chore task.";
        }

        return Outcome.Ok(message, new { root, actions, warnings, setupWorkshop = workshopData, platform = settings.Platform, versioning });
    }

    /// <summary>Hooks paths that earlier sforge versions wrote: the relative or absolute <c>.githooks</c>.</summary>
    private static bool IsOurHooksPath(string value, string target, string root)
    {
        var normalized = value.Replace('\\', '/').TrimEnd('/');
        return string.Equals(normalized, target, StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, ".githooks", StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, Path.Combine(root, ".githooks").Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Creates the setup workshop with the shared files committed. Returns its worktree, or null with an error.</summary>
    private static string? StartSetupWorkshop(string root, GitRunner git, SetupOptions options, out string? error)
    {
        var defaults = new SforgeConfig();
        if (git.HasRemote(defaults.Remote))
        {
            git.TryRun("fetch", "--quiet", defaults.Remote);
        }

        var (baseRef, baseError) = TaskService.ResolveBase(git, defaults);
        if (baseRef is null)
        {
            error = $"{baseError} Create it, then run setup again.";
            return null;
        }

        if (git.BranchExists(SetupBranch) || git.RemoteBranchExists(defaults.Remote, SetupBranch))
        {
            error = $"The branch '{SetupBranch}' already exists without a setup worktree. Merge or delete it, then run setup again.";
            return null;
        }

        var now = options.Now ?? DateTimeOffset.Now;
        var id = TaskId.Create(DateOnly.FromDateTime(now.Date), SetupName);
        var worktree = Path.Combine(root, defaults.WorktreeRoot.Replace('/', Path.DirectorySeparatorChar), id.Value);
        git.Run("worktree", "add", "--no-track", "-b", SetupBranch, worktree, baseRef);

        var config = new SforgeConfig
        {
            Platform = DetectPlatform(git, options.GlabStatus ?? (() => PlatformDetector.RunGlabStatus(options.ExecutablePath))),
            Languages = DetectLanguages(new GitRunner(worktree)),
        };
        config.Save(worktree);
        EnsureGitignore(worktree);

        var task = new GitRunner(worktree);
        task.Run("add", SforgeConfig.FileName, ".gitignore");
        task.Run("commit", "-q", "-m", "chore: set up sforge",
            "-m", "Add .sforge.json and ignore the task worktrees and workshop files.",
            "-m", $"Sforge-Task: {id.Value}");

        var workshop = new Workshop(worktree);
        Directory.CreateDirectory(workshop.LocalFolder);
        File.WriteAllText(Path.Combine(workshop.LocalFolder, ".gitignore"), "*\n");
        var req = ReqFile.CreateSkeleton(id, TaskType.Chore, "Set up sforge", SetupBranch, baseRef, now)
            .Replace("phase: spec", "phase: pr")
            .Replace("## Goal\n\n", "## Goal\n\nAdd the sforge settings (.sforge.json) and the .gitignore entries for task worktrees and workshop files, through a merge request.\n");
        File.WriteAllText(workshop.ReqPath, req);
        StateFile.Write(workshop.StatePath, AgentState.Idle, now);

        error = null;
        return worktree;
    }

    /// <summary>Adds <c>/.claude/worktrees/</c> to <c>.git/info/exclude</c>. Returns true on a change.</summary>
    internal static bool EnsureLocalExclude(GitRunner git)
    {
        var common = git.Run("rev-parse", "--path-format=absolute", "--git-common-dir").Output;
        var path = Path.Combine(common, "info", "exclude");
        var lines = File.Exists(path) ? File.ReadAllLines(path).Select(l => l.Trim()).ToList() : [];
        if (lines.Contains("/.claude/worktrees/"))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var text = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            text += "\n";
        }

        File.WriteAllText(path, text + "# sforge task worktrees\n/.claude/worktrees/\n");
        return true;
    }

    /// <summary>Appends the sforge block to .gitignore when an entry is missing. Returns true on a change.</summary>
    public static bool EnsureGitignore(string root)
    {
        var path = Path.Combine(root, ".gitignore");
        var lines = File.Exists(path) ? File.ReadAllLines(path).Select(l => l.Trim()).ToList() : [];
        var missing = GitignoreEntries.Where(e => !lines.Contains(e)).ToList();
        if (missing.Count == 0)
        {
            return false;
        }

        var text = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            text += "\n";
        }

        if (text.Length > 0)
        {
            text += "\n";
        }

        text += GitignoreHeader + "\n" + string.Join("\n", missing) + "\n";
        File.WriteAllText(path, text);
        return true;
    }

    internal static string DetectPlatform(GitRunner git, Func<string?> glabStatus)
    {
        var url = git.TryRun("remote", "get-url", "origin");
        return PlatformDetector.Detect(url.Success ? url.Output : null, glabStatus);
    }

    internal static List<string> DetectLanguages(GitRunner git)
    {
        var files = git.TryRun("ls-files");
        if (!files.Success)
        {
            return [];
        }

        var languages = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in files.Output.Split('\n'))
        {
            var extension = Path.GetExtension(file.Trim()).ToLowerInvariant();
            switch (extension)
            {
                case ".cs" or ".csproj" or ".xaml":
                    languages.Add("csharp");
                    break;
                case ".c" or ".h":
                    languages.Add("c");
                    break;
                case ".cpp" or ".hpp" or ".cc":
                    languages.Add("cpp");
                    break;
                case ".py":
                    languages.Add("python");
                    break;
            }
        }

        return [.. languages];
    }
}
