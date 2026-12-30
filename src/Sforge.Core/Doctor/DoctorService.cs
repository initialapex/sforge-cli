using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Meeting;
using Sforge.Core.Repo;
using Sforge.Core.Setup;

namespace Sforge.Core.Doctor;

/// <summary>How to fix an item: the app runs <see cref="Commands"/> itself (kind app) or the developer does (kind terminal).</summary>
public sealed record DoctorFix(string Kind, string? Action, string Label, IReadOnlyList<string> Commands, string? Cwd, string? Confirm);

/// <summary>One check of <c>sforge doctor</c>. <see cref="Facts"/> carry the values the app builds its own text from.</summary>
public sealed record DoctorItem(
    string Id,
    string Group,
    string Status,
    string Title,
    string Detail,
    string Why,
    IReadOnlyList<string> WaitsFor,
    IReadOnlyDictionary<string, string> Facts,
    DoctorFix? Fix);

public sealed record DoctorSummary(int Ok, int Need, int Block, int Wait);

public sealed record DoctorReport(IReadOnlyDictionary<string, string> Minimums, IReadOnlyList<DoctorItem> Items, DoctorSummary Summary);

/// <summary>
/// Options of <c>sforge doctor</c>: the folder to check, this process's sforge.exe when it is one, and the runner of the
/// outside programs (claude, gh, glab, git --version), which tests replace.
/// </summary>
public sealed record DoctorOptions(string Directory, string? SforgeExecutable, IProcessRunner Runner);

/// <summary><c>sforge doctor</c>: what the app and the developer need before an agent starts (APP-18, APP-23).</summary>
public static partial class DoctorService
{
    public const string Machine = "machine";
    public const string Repo = "repo";

    public const string Ok = "ok";
    public const string Need = "need";
    public const string Block = "block";
    public const string Wait = "wait";

    private const string App = "app";
    private const string Terminal = "terminal";

    /// <summary>The oldest Claude Code the app works with; minimum versions live only here.</summary>
    public const string MinimumClaudeVersion = "2.1.280";

    // Reasons shared by an item and its waiting form, so a waiting item still says why it matters.
    private const string HostLoginWhy = "Without it the agent cannot push the task branch or open its pull request.";
    private const string ConfigWhy = "The settings (.sforge.json) tell sforge the base branch, the platform, and the worktree folder; without them no task starts.";
    private const string HooksWhy = "The commit-msg hook stops commits that change locked tests without the developer's agreement.";
    private const string RepoCliWhy = "The app and the git hooks call the sforge.exe recorded in this clone; after a plugin update the old path is gone.";

    private static readonly TimeSpan QuickTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PluginListTimeout = TimeSpan.FromSeconds(60);

    [GeneratedRegex(@"(\d+)\.(\d+)\.(\d+)")]
    private static partial Regex VersionPattern();

    private static readonly IReadOnlyDictionary<string, string> NoFacts = new Dictionary<string, string>();

    /// <summary>The installed plugin and the folder Claude Code runs it from; <see cref="Exe"/> is its pinned CLI.</summary>
    private sealed record PluginInfo(string Id, string Version, string Folder)
    {
        public string Tools => Path.Combine(Folder, "tools");

        public string Exe => Path.Combine(Tools, "sforge.exe");
    }

    public static DoctorReport Check(DoctorOptions options)
    {
        var tools = new ToolRunner(options.Runner, options.Directory);

        var claude = CheckClaude(tools);
        var (plugin, pluginInfo) = CheckPlugin(tools, claude);
        var cli = CheckCli(tools, plugin, pluginInfo);
        var git = CheckGit(tools);

        // The executable that fixes repository items: the plugin's, so setup records that path.
        var exe = pluginInfo?.Exe ?? options.SforgeExecutable ?? "sforge";
        var location = git.Status == Ok ? FindRepo(options.Directory) : null;
        var gitRepo = CheckGitRepo(git, location);
        List<DoctorItem> repoItems = location is null
            ?
            [
                WaitFor("sforge-config", Repo, "Settings of this repository", ConfigWhy, "git-repo"),
                WaitFor("git-hooks", Repo, "Git hooks of this clone", HooksWhy, "git-repo"),
                WaitFor("repo-cli", Repo, "sforge.exe of this clone", RepoCliWhy, "git-repo"),
            ]
            : [CheckConfig(location, exe), CheckHooks(location, exe), CheckRepoCli(location, plugin, pluginInfo)];
        var hostLogin = location is null
            ? WaitFor("host-login", Machine, "Hosting login", HostLoginWhy, "git-repo")
            : CheckHostLogin(tools, location, pluginInfo?.Exe ?? options.SforgeExecutable);

        var items = new List<DoctorItem> { claude, plugin, cli, git };
        if (hostLogin is not null)
        {
            items.Add(hostLogin);
        }

        items.Add(gitRepo);
        items.AddRange(repoItems);
        var summary = new DoctorSummary(
            items.Count(i => i.Status == Ok), items.Count(i => i.Status == Need),
            items.Count(i => i.Status == Block), items.Count(i => i.Status == Wait));
        return new DoctorReport(new Dictionary<string, string> { ["claude"] = MinimumClaudeVersion }, items, summary);
    }

    public static Outcome Run(DoctorOptions options)
    {
        var report = Check(options);
        var text = Render(report);
        return report.Items.All(i => i.Status == Ok) ? Outcome.Ok(text, report) : Outcome.Error(text, report);
    }

    // ---- This machine -------------------------------------------------------------------------------------------

    private static DoctorItem CheckClaude(ToolRunner tools)
    {
        const string title = "Claude Code";
        const string why = "The app runs every agent with Claude Code; an older version lacks options the app and sforge use.";
        var result = tools.Run("claude", "--version");
        if (!result.Started)
        {
            return new DoctorItem("claude", Machine, Block, title, "Claude Code is not installed or not on PATH.", why, [],
                Facts(("minimum", MinimumClaudeVersion)),
                new DoctorFix(Terminal, null, "Install Claude Code", ["winget install --id Anthropic.ClaudeCode -e"], null, null));
        }

        var version = result.TimedOut || result.ExitCode != 0 ? null : ParseVersion(result.FirstLine);
        if (version is null)
        {
            // Claude Code started but did not report a version: it is broken, not old, so updating may not help.
            var answer = result.TimedOut
                ? "did not answer in time"
                : $"exited with {result.ExitCode.ToString(CultureInfo.InvariantCulture)}" + (result.FirstLine.Length > 0 ? $": {result.FirstLine}" : string.Empty);
            return new DoctorItem("claude", Machine, Block, title, $"claude --version {answer}.", why, [],
                Facts(("minimum", MinimumClaudeVersion)), null);
        }

        if (Compare(version, MinimumClaudeVersion) < 0)
        {
            return new DoctorItem("claude", Machine, Block, title, $"{version} is older than {MinimumClaudeVersion}.", why, [],
                Facts(("version", version), ("minimum", MinimumClaudeVersion)),
                new DoctorFix(Terminal, null, "Update Claude Code", ["claude update"], null, null));
        }

        return new DoctorItem("claude", Machine, Ok, title, $"{version} (minimum {MinimumClaudeVersion})", why, [],
            Facts(("version", version), ("minimum", MinimumClaudeVersion)), null);
    }

    private static (DoctorItem Item, PluginInfo? Info) CheckPlugin(ToolRunner tools, DoctorItem claude)
    {
        const string title = "sforge plugin";
        const string why = "The forge skills, hooks, and agents come from the sforge plugin.";
        if (claude.Status != Ok)
        {
            return (new DoctorItem("plugin", Machine, Wait, title, "Waits for Claude Code.", why, ["claude"], NoFacts, null), null);
        }

        var result = tools.Run(PluginListTimeout, "claude", "plugin", "list", "--json");
        if (ParseList(result) is not { } list)
        {
            return (new DoctorItem("plugin", Machine, Block, title, $"claude plugin list --json did not answer: {result.FirstLine}", why, [],
                NoFacts, null), null);
        }

        var entries = list.OfType<JsonObject>()
            .Where(p => (Text(p["id"]) ?? string.Empty).StartsWith("sforge@", StringComparison.Ordinal))
            .ToList();
        var entry = entries.FirstOrDefault(Enabled) ?? entries.FirstOrDefault();
        if (entry is null)
        {
            return (new DoctorItem("plugin", Machine, Block, title, "The sforge plugin is not installed.", why, [], NoFacts,
                new DoctorFix(App, "install-plugin", "Install the sforge plugin", [], null, null)), null);
        }

        var id = Text(entry["id"])!;
        var installPath = Text(entry["installPath"]) ?? string.Empty;
        var info = new PluginInfo(id, Text(entry["version"]) ?? string.Empty, PluginFolder(tools, entry, id) ?? installPath);
        var facts = Facts(("id", id), ("version", info.Version), ("installPath", installPath));
        if (!Enabled(entry))
        {
            return (new DoctorItem("plugin", Machine, Block, title, $"{id} {info.Version} is installed but disabled.", why, [], facts,
                new DoctorFix(App, "enable-plugin", "Enable the sforge plugin", [$"claude plugin enable {id}"], null, null)), info);
        }

        return (new DoctorItem("plugin", Machine, Ok, title, $"{id} {info.Version}", why, [], facts, null), info);
    }

    /// <summary>
    /// The folder Claude Code runs the plugin from when that is not <c>installPath</c>; otherwise null. It runs a plugin of
    /// a local-folder marketplace from that folder, and versions such as 2.1.280 do so without reporting readFromFolder.
    /// </summary>
    private static string? PluginFolder(ToolRunner tools, JsonObject entry, string id)
    {
        if (Text(entry["readFromFolder"]) is { Length: > 0 } folder)
        {
            return folder;
        }

        var name = id[(id.IndexOf('@') + 1)..];
        var marketplace = ParseList(tools.Run(PluginListTimeout, "claude", "plugin", "marketplace", "list", "--json"))?
            .OfType<JsonObject>()
            .FirstOrDefault(m => Text(m["name"]) == name && Text(m["source"]) == "directory");
        return Text(marketplace?["path"]) is { Length: > 0 } path ? path : null;
    }

    /// <summary>The JSON array a command printed; null when the command failed or printed something else.</summary>
    private static JsonArray? ParseList(ToolResult result)
    {
        try
        {
            return result.ExitCode == 0 ? JsonNode.Parse(result.StdOut) as JsonArray : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DoctorItem CheckCli(ToolRunner tools, DoctorItem plugin, PluginInfo? info)
    {
        const string title = "sforge CLI";
        const string why = "The skills and git hooks run the sforge CLI that the plugin pins; another version may read or write the workshop files differently.";
        if (plugin.Status != Ok || info is null)
        {
            return new DoctorItem("cli", Machine, Wait, title, "Waits for the sforge plugin.", why, ["plugin"], NoFacts, null);
        }

        var install = Path.Combine(info.Tools, "Install-SforgeCli.ps1");
        var fix = new DoctorFix(App, "install-cli", "Install the sforge CLI the plugin pins",
            [$"powershell -NoProfile -ExecutionPolicy Bypass -File \"{install}\""], null, null);

        string? pinned = null;
        string? sha256 = null;
        try
        {
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(info.Tools, "sforge-cli.json")));
            pinned = Text(manifest?["version"]);
            sha256 = Text(manifest?["sha256"]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Reported below as a missing pin.
        }

        if (string.IsNullOrEmpty(pinned))
        {
            return new DoctorItem("cli", Machine, Block, title, $"The plugin has no readable tools/sforge-cli.json in {info.Tools}.", why, [],
                Facts(("path", info.Exe)), null);
        }

        if (!File.Exists(info.Exe))
        {
            return new DoctorItem("cli", Machine, Block, title, $"{info.Exe} is missing; the plugin pins {pinned}.", why, [],
                Facts(("pinned", pinned), ("path", info.Exe)), fix);
        }

        var installed = ParseVersionText(tools.Run(info.Exe, "--version").FirstLine);
        var facts = Facts(("version", installed), ("pinned", pinned), ("path", info.Exe));
        // Before a version is published (no hash yet), a development build of it, such as 0.3.0-dev, is accepted.
        var versionMatches = installed == pinned
                             || (string.IsNullOrEmpty(sha256) && installed.StartsWith(pinned + "-", StringComparison.Ordinal));
        if (!versionMatches)
        {
            return new DoctorItem("cli", Machine, Block, title, $"{info.Exe} is {(installed.Length == 0 ? "not runnable" : installed)}; the plugin pins {pinned}.",
                why, [], facts, fix);
        }

        if (!string.IsNullOrEmpty(sha256) && !string.Equals(Sha256Of(info.Exe), sha256, StringComparison.OrdinalIgnoreCase))
        {
            return new DoctorItem("cli", Machine, Block, title, $"{info.Exe} reports {installed} but its SHA256 is not the pinned one.", why, [], facts, fix);
        }

        return new DoctorItem("cli", Machine, Ok, title, $"{installed} (pinned {pinned})", why, [], facts, null);
    }

    private static DoctorItem CheckGit(ToolRunner tools)
    {
        const string title = "git";
        const string why = "Every task is a git branch in its own worktree.";
        var result = tools.Run("git", "--version");
        if (!result.Started || result.ExitCode != 0)
        {
            return new DoctorItem("git", Machine, Block, title, "git is not installed or not on PATH.", why, [], NoFacts,
                new DoctorFix(Terminal, null, "Install git", ["winget install --id Git.Git -e"], null, null));
        }

        var version = ParseVersion(result.FirstLine) ?? result.FirstLine;
        return new DoctorItem("git", Machine, Ok, title, version, why, [], Facts(("version", version)), null);
    }

    /// <summary>The gh or glab login for the repository's host; null when the platform has none.</summary>
    private static DoctorItem? CheckHostLogin(ToolRunner tools, RepoLocation location, string? sforgeExecutable)
    {
        const string why = HostLoginWhy;
        var git = new GitRunner(location.MainRoot);
        var config = SforgeConfig.Locate(location.MainRoot);
        var url = git.TryRun("remote", "get-url", config.Remote) is { Success: true } r ? r.Output : null;
        var host = PlatformDetector.HostOf(url);
        if (host is null)
        {
            return null;
        }

        var platform = SforgeConfig.IsSetUp(location.MainRoot)
            ? config.Platform
            : PlatformDetector.Detect(url, () => PlatformDetector.RunGlabStatus(sforgeExecutable, p => tools.Run(p, "auth", "status").TextOrNull));

        switch (platform)
        {
            case "github":
            {
                var gh = HostTool.GitHub;
                var title = "GitHub login (gh)";
                var facts = Facts(("platform", platform), ("host", host), ("tool", gh.Name));
                var result = tools.Run(gh.Name, "auth", "status", "--hostname", host);
                if (!result.Started)
                {
                    return new DoctorItem("host-login", Machine, Need, title, gh.NotInstalled, why, [], facts,
                        new DoctorFix(Terminal, null, $"Install the {gh.Product}", [gh.InstallCommand], null, null));
                }

                return result.ExitCode == 0
                    ? new DoctorItem("host-login", Machine, Ok, title, $"gh is logged in to {host}.", why, [], facts, null)
                    : new DoctorItem("host-login", Machine, Need, title, gh.NotLoggedIn(host), why, [], facts,
                        new DoctorFix(Terminal, null, "Log in with gh", [gh.LoginCommand(host)], null, null));
            }
            case "gitlab":
            {
                var glab = HostTool.GitLab;
                var title = "GitLab login (glab)";
                var facts = Facts(("platform", platform), ("host", host), ("tool", glab.Name));
                var status = PlatformDetector.RunGlabStatus(sforgeExecutable, p => tools.Run(p, "auth", "status").TextOrNull);
                if (status is null)
                {
                    return new DoctorItem("host-login", Machine, Need, title, glab.NotInstalled, why, [], facts,
                        new DoctorFix(Terminal, null, $"Install the {glab.Product}", [glab.InstallCommand], null, null));
                }

                return PlatformDetector.GlabHosts(status).Contains(host)
                    ? new DoctorItem("host-login", Machine, Ok, title, $"glab is logged in to {host}.", why, [], facts, null)
                    : new DoctorItem("host-login", Machine, Need, title, glab.NotLoggedIn(host), why, [], facts,
                        new DoctorFix(Terminal, null, "Log in with glab", [glab.LoginCommand(host)], null, null));
            }
            case "unknown":
                return new DoctorItem("host-login", Machine, Need, "Hosting platform", $"Cannot tell whether {host} is GitHub or GitLab.",
                    why, [], Facts(("platform", platform), ("host", host)),
                    new DoctorFix(Terminal, null, $"Set \"platform\" in {SforgeConfig.FileName} to github, gitlab, or none", [], null, null));
            default:
                return null;
        }
    }

    // ---- This repository ----------------------------------------------------------------------------------------

    private static RepoLocation? FindRepo(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? RepoLocation.Find(directory) : null;
        }
        catch (Exception exception) when (exception is GitException or IOException)
        {
            return null;
        }
    }

    private static DoctorItem CheckGitRepo(DoctorItem git, RepoLocation? location)
    {
        const string title = "Git repository";
        const string why = "sforge works on a git repository.";
        if (git.Status != Ok)
        {
            return new DoctorItem("git-repo", Repo, Wait, title, "Waits for git.", why, ["git"], NoFacts, null);
        }

        return location is null
            ? new DoctorItem("git-repo", Repo, Block, title, "This folder is not inside a git repository.", why, [], NoFacts, null)
            : new DoctorItem("git-repo", Repo, Ok, title, location.MainRoot, why, [], Facts(("root", location.MainRoot)), null);
    }

    private static DoctorItem CheckConfig(RepoLocation location, string exe)
    {
        const string title = "Settings of this repository";
        const string why = ConfigWhy;
        var root = location.MainRoot;
        if (SforgeConfig.InRepository(root))
        {
            return new DoctorItem("sforge-config", Repo, Ok, title, $"{SforgeConfig.FileName} is on the base branch.", why, [], NoFacts, null);
        }

        if (SforgeConfig.SetupWorkshop(root) is { } pending)
        {
            var config = SforgeConfig.Locate(root);
            var branch = SetupService.SetupBranch;
            var facts = Facts(("worktree", pending), ("branch", branch), ("platform", config.Platform));
            var detail = $"{SforgeConfig.FileName} waits in {branch} for its merge into {config.BaseBranch}.";
            var push = $"git push -u {config.Remote} {branch}";
            var fix = config.Platform switch
            {
                "github" => new DoctorFix(App, "open-setup-pr", "Push the setup branch and open its pull request",
                    [push, $"gh pr create --base {config.BaseBranch} --head {branch} --fill"], pending, null),
                "gitlab" => new DoctorFix(App, "open-setup-pr", "Push the setup branch and open its merge request",
                    [push, $"glab mr create --source-branch {branch} --target-branch {config.BaseBranch} --fill --yes"], pending, null),
                _ => new DoctorFix(Terminal, null, $"Merge the setup branch into {config.BaseBranch} on this machine",
                    [$"git switch {config.BaseBranch}", $"git merge --no-ff {branch}"], root, null),
            };
            return new DoctorItem("sforge-config", Repo, Need, title, detail, why, [], facts, fix);
        }

        return new DoctorItem("sforge-config", Repo, Block, title, $"sforge is not set up: there is no {SforgeConfig.FileName}.", why, [], NoFacts,
            SetupFix(exe, root, "Set up sforge in this repository", null));
    }

    private static DoctorItem CheckHooks(RepoLocation location, string exe)
    {
        const string title = "Git hooks of this clone";
        const string why = HooksWhy;
        var root = location.MainRoot;
        var git = new GitRunner(root);
        var folder = GitHookScripts.FolderFor(git);
        var target = folder.Replace('\\', '/');
        var current = git.TryRun("config", "--local", "--get", "core.hooksPath") is { Success: true } r ? r.Output : null;
        if (current is null)
        {
            return new DoctorItem("git-hooks", Repo, Need, title, "core.hooksPath is not set: the sforge git hooks do not run.", why, [],
                Facts(("expected", target)), SetupFix(exe, root, "Install the sforge git hooks", null));
        }

        var facts = Facts(("hooksPath", current), ("expected", target));
        if (!SetupService.IsOurHooksPath(current, target, root))
        {
            return new DoctorItem("git-hooks", Repo, Need, title, $"core.hooksPath is '{current}'; sforge would replace it.", why, [], facts,
                SetupFix(exe, root, "Replace core.hooksPath with the sforge git hooks",
                    $"core.hooksPath is already '{current}'. Git runs only one hooks folder, so its hooks stop running. Replace it with sforge's?"));
        }

        // An older sforge's .githooks path counts as ours, but setup still has to move it.
        var upToDate = string.Equals(current.Replace('\\', '/').TrimEnd('/'), target, StringComparison.OrdinalIgnoreCase)
                       && GitHookScripts.Names.All(n => File.Exists(Path.Combine(folder, n)) && File.ReadAllText(Path.Combine(folder, n)) == GitHookScripts.For(n));
        return upToDate
            ? new DoctorItem("git-hooks", Repo, Ok, title, target, why, [], facts, null)
            : new DoctorItem("git-hooks", Repo, Need, title, "The sforge git hooks are missing or from an older version.", why, [], facts,
                SetupFix(exe, root, "Update the sforge git hooks", null));
    }

    private static DoctorItem CheckRepoCli(RepoLocation location, DoctorItem plugin, PluginInfo? info)
    {
        const string title = "sforge.exe of this clone";
        const string why = RepoCliWhy;
        if (plugin.Status != Ok || info is null)
        {
            return new DoctorItem("repo-cli", Repo, Wait, title, "Waits for the sforge plugin.", why, ["plugin"], NoFacts, null);
        }

        var root = location.MainRoot;
        var recorded = new GitRunner(root).TryRun("config", "--local", "--get", "sforge.exe") is { Success: true } r ? r.Output : null;
        var expected = info.Exe;
        var fix = SetupFix(expected, root, "Record the plugin's sforge.exe in this clone", null);
        if (recorded is null)
        {
            return new DoctorItem("repo-cli", Repo, Need, title, "This clone records no sforge.exe.", why, [], Facts(("expected", expected)), fix);
        }

        var facts = Facts(("recorded", recorded), ("expected", expected));
        return SamePath(recorded, expected) && File.Exists(recorded)
            ? new DoctorItem("repo-cli", Repo, Ok, title, recorded, why, [], facts, null)
            : new DoctorItem("repo-cli", Repo, Need, title, $"This clone records {recorded}, not the plugin's {expected}.", why, [], facts, fix);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------

    private static DoctorFix SetupFix(string exe, string root, string label, string? confirm) =>
        new(App, "setup", label,
            [$"& \"{exe}\" setup --repo \"{root}\"" + (confirm is null ? string.Empty : " --replace-hooks-path")], null, confirm);

    private static DoctorItem WaitFor(string id, string group, string title, string why, string dependency) =>
        new(id, group, Wait, title, $"Waits for {dependency}.", why, [dependency], NoFacts, null);

    /// <summary>The node's string value; null when it is missing or not a string (outside programs may change their JSON).</summary>
    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool Enabled(JsonObject entry) =>
        entry["enabled"] is JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled;

    private static IReadOnlyDictionary<string, string> Facts(params (string Name, string Value)[] facts) =>
        facts.ToDictionary(f => f.Name, f => f.Value, StringComparer.Ordinal);

    private static string? ParseVersion(string text) => VersionPattern().Match(text) is { Success: true } m ? m.Value : null;

    /// <summary>The version a <c>--version</c> line names, with a pre-release suffix such as -dev or -3-g1a2b3c4.</summary>
    private static string ParseVersionText(string text) => text.Trim().Split(' ', 2)[0];

    private static int Compare(string version, string minimum)
    {
        static Version Of(string text)
        {
            var m = VersionPattern().Match(text);
            return new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
        }

        return Of(version).CompareTo(Of(minimum));
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>The readable list: two groups, one line per item, and the fix under each item that is not ok.</summary>
    private static string Render(DoctorReport report)
    {
        var text = new StringBuilder();
        foreach (var (group, heading) in new[] { (Machine, "This machine"), (Repo, "This repository") })
        {
            text.Append(heading).Append('\n');
            foreach (var item in report.Items.Where(i => i.Group == group))
            {
                text.Append("  ").Append($"[{item.Status}]".PadRight(8)).Append(item.Title).Append(": ").Append(item.Detail).Append('\n');
                if (item.Fix is not { } fix)
                {
                    continue;
                }

                var who = fix.Kind == App ? "sforge-app can do it" : "run in a terminal";
                text.Append("          Fix (").Append(who).Append("): ").Append(fix.Label).Append('\n');
                if (fix.Confirm is not null)
                {
                    text.Append("          Asks first: ").Append(fix.Confirm).Append('\n');
                }

                foreach (var command in fix.Commands)
                {
                    text.Append("            ").Append(command).Append('\n');
                }

                if (fix.Cwd is not null)
                {
                    text.Append("            (in ").Append(fix.Cwd).Append(")\n");
                }
            }
        }

        var s = report.Summary;
        text.Append(CultureInfo.InvariantCulture, $"{s.Ok} ok, {s.Need} need, {s.Block} block, {s.Wait} wait.");
        return text.ToString();
    }

    /// <summary>Runs one outside program; standard error lines are kept apart from standard output.</summary>
    private sealed class ToolRunner(IProcessRunner runner, string directory)
    {
        public ToolResult Run(string file, params string[] arguments) => Run(QuickTimeout, file, arguments);

        public ToolResult Run(TimeSpan timeout, string file, params string[] arguments)
        {
            var folder = System.IO.Directory.Exists(directory) ? directory : Path.GetTempPath();
            var result = runner.Run(new ProcessSpec(file, arguments, new Dictionary<string, string>(), folder), timeout);
            var started = !(result.ExitCode == -1 && !result.TimedOut && result.Output.FirstOrDefault()?.StartsWith("Cannot start", StringComparison.Ordinal) == true);
            return new ToolResult(started, result.ExitCode, result.TimedOut, result.Output);
        }
    }

    private sealed record ToolResult(bool Started, int ExitCode, bool TimedOut, IReadOnlyList<string> Lines)
    {
        public string StdOut => string.Join("\n", Lines.Where(l => !l.StartsWith("stderr: ", StringComparison.Ordinal)));

        public string FirstLine => Lines.Select(l => l.StartsWith("stderr: ", StringComparison.Ordinal) ? l[8..] : l)
            .FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? string.Empty;

        /// <summary>All output, standard error included (glab writes its status there); null when the program did not start.</summary>
        public string? TextOrNull => Started
            ? string.Join("\n", Lines.Select(l => l.StartsWith("stderr: ", StringComparison.Ordinal) ? l[8..] : l))
            : null;
    }
}
