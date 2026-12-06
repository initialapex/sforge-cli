using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Setup;

/// <summary>Options of <c>sforge setup</c>.</summary>
/// <summary>Options of <c>sforge setup</c>. <paramref name="GlabStatus"/> replaces running glab, for tests.</summary>
public sealed record SetupOptions(string Directory, string? ExecutablePath, bool ReplaceHooksPath, Func<string?>? GlabStatus = null);

/// <summary>
/// Deploys sforge into a repository (T0-4b, T7-4). Every step converges to the same end
/// state when run again (Make Operations Idempotent).
/// </summary>
public static class SetupService
{
    public const string GitignoreHeader = "# sforge: local task worktrees and workshop files (never committed)";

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

        // 1. The hooks path is checked first so a conflict changes nothing (T7-4).
        // The path is absolute: a relative core.hooksPath resolves inside each worktree, and a task
        // worktree may start from a commit that does not have the .githooks folder yet.
        var hooksTarget = Path.Combine(root, GitHookScripts.FolderName).Replace('\\', '/');
        var hooksPath = git.TryRun("config", "--local", "--get", "core.hooksPath");
        var currentHooksPath = hooksPath.Success ? hooksPath.Output : null;
        var ours = currentHooksPath is not null
            && string.Equals(currentHooksPath.Replace('\\', '/').TrimEnd('/'), hooksTarget, StringComparison.OrdinalIgnoreCase);
        var oursRelative = currentHooksPath is not null
            && string.Equals(currentHooksPath.Replace('\\', '/').TrimEnd('/'), GitHookScripts.FolderName, StringComparison.OrdinalIgnoreCase);
        if (currentHooksPath is not null && !ours && !oursRelative && !options.ReplaceHooksPath)
        {
            return Outcome.NeedsConfirmation(
                $"core.hooksPath is already set to '{currentHooksPath}'. Git runs only one hooks folder, so " +
                "sforge would replace it. Ask the developer; run setup again with --replace-hooks-path to replace it.",
                new { currentHooksPath });
        }

        // 2. Configuration file.
        if (SforgeConfig.Exists(root))
        {
            SforgeConfig.Load(root);
        }
        else
        {
            var config = new SforgeConfig
            {
                Platform = DetectPlatform(git, options.GlabStatus ?? PlatformDetector.RunGlabStatus),
                Languages = DetectLanguages(git),
            };
            config.Save(root);
            actions.Add($"created {SforgeConfig.FileName} (platform: {config.Platform}, languages: {string.Join(", ", config.Languages)})");
        }

        // 3. .gitignore entries.
        if (EnsureGitignore(root))
        {
            actions.Add("added sforge entries to .gitignore");
        }

        // 4. Git hook scripts and the hooks path.
        var hooksFolder = Path.Combine(root, GitHookScripts.FolderName);
        Directory.CreateDirectory(hooksFolder);
        foreach (var name in GitHookScripts.Names)
        {
            var path = Path.Combine(hooksFolder, name);
            var content = GitHookScripts.For(name);
            if (File.Exists(path) && File.ReadAllText(path) == content)
            {
                continue;
            }

            if (File.Exists(path) && !File.ReadAllText(path).Contains(GitHookScripts.Marker, StringComparison.Ordinal))
            {
                return Outcome.NeedsConfirmation(
                    $"{GitHookScripts.FolderName}/{name} exists and was not written by sforge. Ask the developer how to merge it.",
                    new { path });
            }

            File.WriteAllText(path, content);
            actions.Add($"wrote {GitHookScripts.FolderName}/{name}");
        }

        if (!ours)
        {
            git.Run("config", "--local", "core.hooksPath", hooksTarget);
            actions.Add($"set core.hooksPath to {hooksTarget}" +
                (currentHooksPath is null ? string.Empty : $" (was '{currentHooksPath}')"));
        }

        // 5. Where this machine's git hooks find the executable (local config, never committed).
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

        // 6. Warnings that need the developer, reported but not fixed here.
        var warnings = new List<string>();
        var settings = SforgeConfig.Load(root);
        if (!git.BranchExists(settings.BaseBranch)
            && !git.RemoteBranchExists(settings.Remote, settings.BaseBranch))
        {
            warnings.Add($"the base branch '{settings.BaseBranch}' does not exist; tasks cannot start until it does");
        }

        if (settings.Platform == "unknown")
        {
            var host = PlatformDetector.HostOf(git.TryRun("remote", "get-url", settings.Remote).Output);
            warnings.Add($"cannot tell whether {host} is GitHub or GitLab (glab is not logged in to it): ask the developer and set \"platform\" in {SforgeConfig.FileName} to github, gitlab, or none");
        }

        var message = actions.Count == 0
            ? $"sforge is already set up in {root}."
            : $"sforge setup in {root}:\n- " + string.Join("\n- ", actions);
        if (warnings.Count > 0)
        {
            message += "\nWarnings:\n- " + string.Join("\n- ", warnings);
        }

        return Outcome.Ok(message, new { root, actions, warnings });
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
