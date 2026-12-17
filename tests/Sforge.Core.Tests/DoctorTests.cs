using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Doctor;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

/// <summary>Answers the outside programs that doctor runs; a program without an answer cannot be started.</summary>
public sealed class FakeTools : IProcessRunner
{
    private readonly Dictionary<string, ProcessResult> _answers = new(StringComparer.OrdinalIgnoreCase);

    public void Answer(string commandLine, int exitCode, params string[] output) =>
        _answers[commandLine] = new ProcessResult(exitCode, output);

    public void Remove(string commandLine) => _answers.Remove(commandLine);

    public ProcessResult Run(ProcessSpec spec, TimeSpan timeout) =>
        _answers.TryGetValue(string.Join(" ", spec.Arguments.Prepend(spec.File)), out var result)
            ? result
            : new ProcessResult(-1, [$"Cannot start {spec.File}: not found"]);
}

/// <summary><c>sforge doctor</c> with fake tools (doctor.*).</summary>
public sealed class DoctorTests : IDisposable
{
    private const string PinnedVersion = "0.3.0";
    private readonly TempRepo _repo = new();
    private readonly FakeTools _tools = new();
    private readonly string _plugin;

    public DoctorTests()
    {
        _plugin = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "plugin");
        Directory.CreateDirectory(Path.Combine(_plugin, "tools"));
        File.WriteAllText(Path.Combine(_plugin, "tools", "sforge-cli.json"),
            $$"""{ "version": "{{PinnedVersion}}", "url": "https://example.invalid/v{version}/sforge.exe", "sha256": "" }""");
        // The git hooks that setup installs run this file on every commit: a script that accepts the message.
        File.WriteAllText(PluginExe, "#!/bin/sh\nexit 0\n");

        _repo.SetUpSforge(PluginExe);
        _repo.Git.Run("remote", "add", "origin", "https://github.com/o/r.git");
        SetPlatform(_repo.Root, "github");

        _tools.Answer("claude --version", 0, "2.1.339 (Claude Code)");
        SetPluginList(enabled: true);
        _tools.Answer($"{PluginExe} --version", 0, PinnedVersion);
        _tools.Answer("git --version", 0, "git version 2.56.0.windows.2");
        _tools.Answer("gh auth status --hostname github.com", 0, "github.com", "  ✓ Logged in to github.com account o");
    }

    public void Dispose() => _repo.Dispose();

    private string PluginExe => Path.Combine(_plugin, "tools", "sforge.exe");

    private void SetPluginList(bool enabled) =>
        _tools.Answer("claude plugin list --json", 0,
            new JsonArray(new JsonObject
            {
                ["id"] = "sforge@sforge",
                ["version"] = PinnedVersion,
                ["scope"] = "user",
                ["enabled"] = enabled,
                ["installPath"] = _plugin,
            }).ToJsonString());

    /// <summary>Puts a .sforge.json with the platform into <paramref name="folder"/>, which wins over the base branch's.</summary>
    private static void SetPlatform(string folder, string platform) =>
        File.WriteAllText(Path.Combine(folder, ".sforge.json"),
            $$"""{ "version": 1, "baseBranch": "develop", "mainBranch": "main", "remote": "origin", "platform": "{{platform}}" }""");

    private DoctorReport Check(string? folder = null) => DoctorService.Check(new DoctorOptions(folder ?? _repo.Root, null, _tools));

    private static DoctorItem Item(DoctorReport report, string id) => report.Items.Single(i => i.Id == id);

    [Fact]
    [Trait("AC", "doctor.all-ok")]
    public void Everything_IsOk()
    {
        var report = Check();

        Assert.Equal(["claude", "plugin", "cli", "git", "host-login", "git-repo", "sforge-config", "git-hooks", "repo-cli"],
            report.Items.Select(i => i.Id));
        Assert.All(report.Items, i => Assert.True(i.Status == DoctorService.Ok, $"{i.Id}: {i.Status} {i.Detail}"));
        Assert.All(report.Items, i => Assert.Null(i.Fix));
        Assert.Equal(["machine", "machine", "machine", "machine", "machine", "repo", "repo", "repo", "repo"], report.Items.Select(i => i.Group));
        Assert.Equal(new DoctorSummary(9, 0, 0, 0), report.Summary);
        Assert.Equal("2.1.280", report.Minimums["claude"]);
        Assert.Equal("2.1.339", Item(report, "claude").Facts["version"]);
        Assert.Equal(PinnedVersion, Item(report, "plugin").Facts["version"]);
        Assert.Equal(ExitCodes.Ok, DoctorService.Run(new DoctorOptions(_repo.Root, null, _tools)).ExitCode);
    }

    [Fact]
    [Trait("AC", "doctor.claude")]
    public void AnOldClaudeCode_Blocks()
    {
        _tools.Answer("claude --version", 0, "2.1.279 (Claude Code)");

        var report = Check();

        var claude = Item(report, "claude");
        Assert.Equal(DoctorService.Block, claude.Status);
        Assert.Equal("2.1.279", claude.Facts["version"]);
        Assert.Equal("2.1.280", claude.Facts["minimum"]);
        Assert.Equal("terminal", claude.Fix!.Kind);
        Assert.Equal(["claude update"], claude.Fix.Commands);
        Assert.Equal(DoctorService.Wait, Item(report, "plugin").Status);
        Assert.Contains("claude", Item(report, "plugin").WaitsFor);
        Assert.Equal(DoctorService.Wait, Item(report, "cli").Status);
        Assert.Equal(ExitCodes.Error, DoctorService.Run(new DoctorOptions(_repo.Root, null, _tools)).ExitCode);
    }

    [Fact]
    [Trait("AC", "doctor.claude")]
    public void AMissingClaudeCode_Blocks()
    {
        _tools.Remove("claude --version");

        var claude = Item(Check(), "claude");

        Assert.Equal(DoctorService.Block, claude.Status);
        Assert.Equal(["winget install --id Anthropic.ClaudeCode -e"], claude.Fix!.Commands);
    }

    [Fact]
    [Trait("AC", "doctor.plugin-cli")]
    public void AMissingPlugin_BlocksAndLeavesTheInstallToTheApp()
    {
        _tools.Answer("claude plugin list --json", 0, "[]");

        var report = Check();

        var plugin = Item(report, "plugin");
        Assert.Equal(DoctorService.Block, plugin.Status);
        Assert.Equal("app", plugin.Fix!.Kind);
        Assert.Equal("install-plugin", plugin.Fix.Action);
        Assert.Empty(plugin.Fix.Commands);
        Assert.Equal(DoctorService.Wait, Item(report, "cli").Status);
        Assert.Equal(DoctorService.Wait, Item(report, "repo-cli").Status);
    }

    [Fact]
    [Trait("AC", "doctor.plugin-cli")]
    public void ADisabledPlugin_Blocks()
    {
        SetPluginList(enabled: false);

        var plugin = Item(Check(), "plugin");

        Assert.Equal(DoctorService.Block, plugin.Status);
        Assert.Equal("enable-plugin", plugin.Fix!.Action);
        Assert.Equal(["claude plugin enable sforge@sforge"], plugin.Fix.Commands);
    }

    [Fact]
    [Trait("AC", "doctor.plugin-cli")]
    public void ACliOfAnotherVersion_Blocks()
    {
        _tools.Answer($"{PluginExe} --version", 0, "0.2.0");

        var cli = Item(Check(), "cli");

        Assert.Equal(DoctorService.Block, cli.Status);
        Assert.Equal("0.2.0", cli.Facts["version"]);
        Assert.Equal(PinnedVersion, cli.Facts["pinned"]);
        Assert.Equal("install-cli", cli.Fix!.Action);
        Assert.Contains(Path.Combine(_plugin, "tools", "Install-SforgeCli.ps1"), cli.Fix.Commands.Single());
    }

    [Fact]
    [Trait("AC", "doctor.host-login")]
    public void GhNotLoggedIn_IsNeeded()
    {
        _tools.Answer("gh auth status --hostname github.com", 1, "You are not logged into any GitHub hosts.");

        var login = Item(Check(), "host-login");

        Assert.Equal(DoctorService.Need, login.Status);
        Assert.Equal("terminal", login.Fix!.Kind);
        Assert.Equal(["gh auth login --hostname github.com"], login.Fix.Commands);
        Assert.Equal("github.com", login.Facts["host"]);
    }

    [Fact]
    [Trait("AC", "doctor.host-login")]
    public void AMissingGh_IsNeeded()
    {
        _tools.Remove("gh auth status --hostname github.com");

        var login = Item(Check(), "host-login");

        Assert.Equal(DoctorService.Need, login.Status);
        Assert.Equal(["winget install --id GitHub.cli -e"], login.Fix!.Commands);
    }

    [Fact]
    [Trait("AC", "doctor.host-login")]
    public void GlabNotLoggedInToTheRemotesHost_IsNeeded()
    {
        _repo.Git.Run("remote", "set-url", "origin", "git@gitlab.example.com:o/r.git");
        SetPlatform(_repo.Root, "gitlab");
        _tools.Answer("glab auth status", 0, "gitlab.com", "  ✓ Logged in to gitlab.com as o");

        var login = Item(Check(), "host-login");

        Assert.Equal(DoctorService.Need, login.Status);
        Assert.Equal(["glab auth login --hostname gitlab.example.com"], login.Fix!.Commands);
    }

    [Fact]
    [Trait("AC", "doctor.host-login")]
    public void PlatformNone_HasNoLoginItem()
    {
        SetPlatform(_repo.Root, "none");

        Assert.DoesNotContain(Check().Items, i => i.Id == "host-login");
    }

    [Fact]
    [Trait("AC", "doctor.repo")]
    public void AFolderOutsideARepository_Blocks()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "plain");
        Directory.CreateDirectory(folder);
        try
        {
            var report = Check(folder);

            var repo = Item(report, "git-repo");
            Assert.Equal(DoctorService.Block, repo.Status);
            Assert.Null(repo.Fix);
            Assert.Equal(DoctorService.Wait, Item(report, "sforge-config").Status);
            Assert.Equal(DoctorService.Wait, Item(report, "git-hooks").Status);
            Assert.Equal(DoctorService.Wait, Item(report, "repo-cli").Status);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }
    }

    [Fact]
    [Trait("AC", "doctor.repo")]
    public void ARepositoryWithoutSforge_Blocks()
    {
        using var plain = new TempRepo();

        var report = Check(plain.Root);

        var config = Item(report, "sforge-config");
        Assert.Equal(DoctorService.Block, config.Status);
        Assert.Equal("app", config.Fix!.Kind);
        Assert.Equal("setup", config.Fix.Action);
        Assert.Contains("setup --repo", config.Fix.Commands.Single());
        Assert.Equal(DoctorService.Need, Item(report, "git-hooks").Status);
    }

    [Fact]
    [Trait("AC", "doctor.repo")]
    public void AWaitingSetupWorkshop_IsNeededWithThePullRequestAction()
    {
        using var pending = new TempRepo();
        Setup.SetupService.Run(new Setup.SetupOptions(pending.Root, PluginExe, false, () => null, MeetingWorkshop.Now));
        var worktree = Config.SforgeConfig.SetupWorkshop(pending.Root)!;
        SetPlatform(worktree, "github");
        pending.Git.Run("remote", "add", "origin", "https://github.com/o/r.git");

        var config = Item(Check(pending.Root), "sforge-config");

        Assert.Equal(DoctorService.Need, config.Status);
        Assert.Equal("app", config.Fix!.Kind);
        Assert.Equal("open-setup-pr", config.Fix.Action);
        Assert.Equal(worktree, config.Fix.Cwd);
        Assert.Contains(config.Fix.Commands, c => c.Contains("push", StringComparison.Ordinal) && c.Contains("chore/sforge-setup", StringComparison.Ordinal));
        Assert.Contains(config.Fix.Commands, c => c.StartsWith("gh pr create", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("AC", "doctor.repo")]
    public void HooksPathNotSet_IsNeeded()
    {
        _repo.Git.Run("config", "--unset", "core.hooksPath");

        var hooks = Item(Check(), "git-hooks");

        Assert.Equal(DoctorService.Need, hooks.Status);
        Assert.Equal("setup", hooks.Fix!.Action);
        Assert.Null(hooks.Fix.Confirm);
        Assert.DoesNotContain("--replace-hooks-path", hooks.Fix.Commands.Single());
    }

    [Fact]
    [Trait("AC", "doctor.repo")]
    public void AnotherHooksPath_IsNeededWithAConfirmation()
    {
        _repo.Git.Run("config", "core.hooksPath", ".husky");

        var hooks = Item(Check(), "git-hooks");

        Assert.Equal(DoctorService.Need, hooks.Status);
        Assert.Equal(".husky", hooks.Facts["hooksPath"]);
        Assert.Contains(".husky", hooks.Fix!.Confirm);
        Assert.Contains("--replace-hooks-path", hooks.Fix.Commands.Single());
    }

    [Fact]
    [Trait("AC", "doctor.repo")]
    public void AnotherRecordedSforgeExe_IsNeeded()
    {
        _repo.Git.Run("config", "sforge.exe", "C:/elsewhere/sforge.exe");

        var cli = Item(Check(), "repo-cli");

        Assert.Equal(DoctorService.Need, cli.Status);
        Assert.Equal("C:/elsewhere/sforge.exe", cli.Facts["recorded"]);
        Assert.Equal("setup", cli.Fix!.Action);
        Assert.StartsWith($"& \"{PluginExe}\" setup --repo", cli.Fix.Commands.Single());
    }

    [Theory]
    [InlineData(1, false, "exited with 1: boom")]
    [InlineData(0, true, "did not answer in time")]
    public void AClaudeCodeThatDoesNotReportItsVersion_BlocksWithoutCallingItOld(int exitCode, bool timedOut, string expected)
    {
        _tools.Answer("claude --version", 0, "unused");
        var tools = new TimedOutClaude(_tools, exitCode, timedOut);

        var claude = DoctorService.Check(new DoctorOptions(_repo.Root, null, tools)).Items.Single(i => i.Id == "claude");

        Assert.Equal(DoctorService.Block, claude.Status);
        Assert.Contains(expected, claude.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("older", claude.Detail, StringComparison.Ordinal);
        Assert.False(claude.Facts.ContainsKey("version"));
        Assert.Null(claude.Fix);
    }

    [Fact]
    public void AClaudeCodeWithoutAVersionNumber_BlocksWithoutCallingItOld()
    {
        _tools.Answer("claude --version", 0, "Claude Code");

        var claude = Item(Check(), "claude");

        Assert.Equal(DoctorService.Block, claude.Status);
        Assert.DoesNotContain("older", claude.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void APluginListWithUnexpectedTypes_IsReadWithoutFailing()
    {
        _tools.Answer("claude plugin list --json", 0,
            new JsonArray(
                new JsonObject { ["id"] = 42, ["enabled"] = true },
                new JsonObject { ["id"] = "sforge@sforge", ["version"] = 3, ["enabled"] = "yes", ["installPath"] = _plugin })
            .ToJsonString());

        var plugin = Item(Check(), "plugin");

        Assert.Equal(DoctorService.Block, plugin.Status);
        Assert.Equal("enable-plugin", plugin.Fix!.Action);
        Assert.Equal(string.Empty, plugin.Facts["version"]);
    }

    [Fact]
    public void WaitingItems_SayWhyTheyMatter()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "plain");
        Directory.CreateDirectory(folder);
        try
        {
            var report = Check(folder);

            Assert.All(report.Items, i => Assert.False(string.IsNullOrWhiteSpace(i.Why), $"{i.Id} has no why"));
            Assert.Contains(report.Items, i => i.Status == DoctorService.Wait);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true);
        }
    }

    [Fact]
    public void EachFix_SaysWhoRunsIt()
    {
        SetPluginList(enabled: false);
        Assert.Equal("app", Item(Check(), "plugin").Fix!.Kind);

        SetPluginList(enabled: true);
        _tools.Answer($"{PluginExe} --version", 0, "0.2.0");
        Assert.Equal("app", Item(Check(), "cli").Fix!.Kind);

        _tools.Remove("claude --version");
        Assert.Equal("terminal", Item(Check(), "claude").Fix!.Kind);

        _tools.Answer("claude --version", 0, "2.1.339 (Claude Code)");
        _repo.Git.Run("config", "--unset", "core.hooksPath");
        Assert.Equal("app", Item(Check(), "git-hooks").Fix!.Kind);
    }

    /// <summary>Answers <c>claude --version</c> with a failure or a timeout and everything else as <paramref name="inner"/> does.</summary>
    private sealed class TimedOutClaude(IProcessRunner inner, int exitCode, bool timedOut) : IProcessRunner
    {
        public ProcessResult Run(ProcessSpec spec, TimeSpan timeout) =>
            spec.File == "claude" && spec.Arguments.SequenceEqual(["--version"])
                ? new ProcessResult(exitCode, exitCode == 0 ? [] : ["stderr: boom"], timedOut)
                : inner.Run(spec, timeout);
    }
}

/// <summary><c>sforge doctor</c> through the command line, with this machine's real tools (doctor.cli).</summary>
public sealed class DoctorCliTests
{
    private static (int Code, string Out) Run(string cwd, params string[] args)
    {
        var stdout = new StringWriter();
        var code = Program.Run(args, new StringReader(string.Empty), stdout, new StringWriter(), cwd);
        return (code, stdout.ToString());
    }

    [Fact]
    [Trait("AC", "doctor.cli")]
    public void DoctorJson_PrintsTheEnvelopeAndTheText_ListsBothGroups()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();

        var (code, output) = Run(repo.Root, "doctor", "--json");

        var json = JsonNode.Parse(output)!;
        Assert.Equal(code, json["exitCode"]!.GetValue<int>());
        Assert.NotNull(json["message"]);
        var items = json["data"]!["items"]!.AsArray();
        Assert.Equal("ok", items.Single(i => i!["id"]!.GetValue<string>() == "git-repo")!["status"]!.GetValue<string>());
        Assert.Equal("ok", items.Single(i => i!["id"]!.GetValue<string>() == "sforge-config")!["status"]!.GetValue<string>());
        Assert.All(items, i => Assert.Contains(i!["status"]!.GetValue<string>(), new[] { "ok", "need", "block", "wait" }));
        Assert.Equal(items.All(i => i!["status"]!.GetValue<string>() == "ok"), code == 0);

        var (textCode, text) = Run(repo.Root, "doctor");
        Assert.Equal(code, textCode);
        Assert.Contains("This machine", text);
        Assert.Contains("This repository", text);
        Assert.Matches(@"\[(ok|need|block|wait)\]", text);
    }
}
