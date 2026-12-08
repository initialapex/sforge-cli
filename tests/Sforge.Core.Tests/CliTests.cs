using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sforge.Cli;

namespace Sforge.Core.Tests;

/// <summary>Drives the command line through <see cref="Program.Run"/>, as skills and hooks do.</summary>
public class CliTests
{
    private static (int Code, string Out, string Err) Run(string cwd, string stdin, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run(args, new StringReader(stdin), stdout, stderr, cwd);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void Version_Prints()
    {
        var (code, output, _) = Run(Environment.CurrentDirectory, string.Empty, "--version");
        Assert.Equal(0, code);
        // The version comes from the git tags, so only its form is fixed.
        Assert.Matches(@"^\d+\.\d+\.\d+", output.Trim());
    }

    [Fact]
    public void VersionOption_AfterACommandIsAnOption()
    {
        var parsed = Arguments.Parse(["start", "--type", "hotfix", "--name", "crash", "--version", "1.2.3"]);
        Assert.Equal("1.2.3", parsed.Option("version"));
        Assert.Equal(["start"], parsed.Positional);
        Assert.Equal(["--version"], Arguments.Parse(["--version"]).Positional);
    }

    [Fact]
    public void ReleaseStart_TakesTheVersionFromTheCommandLine()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        repo.Git.Run("tag", "v0.1.0", "main");

        var (code, output, error) = Run(repo.Root, string.Empty, "release", "start", "--version", "0.2.0");

        Assert.True(code == 0, error);
        Assert.Contains("Started release/v0.2.0", output);
    }

    [Fact]
    [Trait("AC", "help.usage-current")]
    public void Help_DescribesTheCurrentCommands()
    {
        var (code, output, _) = Run(Environment.CurrentDirectory, string.Empty, "help");

        Assert.Equal(0, code);
        Assert.Single(Regex.Matches(output, "Hook entry points"));
        Assert.DoesNotContain("milestone", output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("claude post-edit", output);

        // The release line is followed by its own description, which names the steps.
        var lines = output.Replace("\r\n", "\n").Split('\n');
        var release = Array.FindIndex(lines, l => l.TrimStart().StartsWith("release plan", StringComparison.Ordinal));
        var description = lines[release + 1];
        Assert.StartsWith("     ", description);
        foreach (var step in new[] { "plan", "start", "tag", "finish" })
        {
            Assert.Contains(step, description, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    [Trait("AC", "help.usage-current")]
    public void CheckUsage_NamesEveryCheck()
    {
        var (code, _, error) = Run(Environment.CurrentDirectory, string.Empty, "check", "nothing");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("spec", error);
        Assert.Contains("pr", error);
        Assert.Contains("automation-id", error);
    }

    [Fact]
    public void UnknownCommand_IsAUsageError() =>
        Assert.Equal(ExitCodes.Usage, Run(Environment.CurrentDirectory, string.Empty, "frobnicate").Code);

    [Fact]
    public void SetupStartList_WorkEndToEndWithJson()
    {
        using var repo = new TempRepo();

        var setup = JsonNode.Parse(Run(repo.Root, string.Empty, "setup", "--json").Out)!;
        Assert.Equal(0, setup["exitCode"]!.GetValue<int>());
        Assert.Equal("chore/sforge-setup", setup["data"]!["setupWorkshop"]!["branch"]!.GetValue<string>());

        var start = Run(repo.Root, string.Empty, "start", "--type", "fix", "--name", "crash", "--title", "Crash on start", "--json");
        Assert.Equal(0, start.Code);
        var started = JsonNode.Parse(start.Out)!;
        Assert.Equal("fix/crash", started["data"]!["branch"]!.GetValue<string>());

        // The pending setup workshop is listed next to the new task.
        var list = JsonNode.Parse(Run(repo.Root, string.Empty, "list", "--json").Out)!;
        var titles = list["data"]!["workshops"]!.AsArray().Select(w => w!["title"]!.GetValue<string>()).ToList();
        Assert.Equal(["Crash on start", "Set up sforge"], titles.Order());
    }

    [Fact]
    public void Guard_ReportsTheDecision()
    {
        var ask = Run(Environment.CurrentDirectory, string.Empty, "guard", "--command", "gh pr merge 3");
        Assert.Equal(ExitCodes.NeedsConfirmation, ask.Code);
        Assert.Contains("gh-pr-merge", ask.Out);

        var allow = Run(Environment.CurrentDirectory, string.Empty, "guard", "--command", "gh pr view 3");
        Assert.Equal(0, allow.Code);
    }

    [Fact]
    public void HookPreToolUse_ReadsStdin()
    {
        var input = """{"tool_name":"Bash","tool_input":{"command":"git push --force origin feat/x"}}""";
        var (code, output, _) = Run(Environment.CurrentDirectory, input, "hook", "claude", "pre-tool-use");
        Assert.Equal(0, code);
        Assert.Contains("\"permissionDecision\":\"ask\"", output);
    }
}
