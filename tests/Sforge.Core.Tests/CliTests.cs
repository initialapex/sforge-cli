using System.Text.Json.Nodes;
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
        Assert.StartsWith("0.1.0", output.Trim());
    }

    [Fact]
    public void UnknownCommand_IsAUsageError() =>
        Assert.Equal(ExitCodes.Usage, Run(Environment.CurrentDirectory, string.Empty, "frobnicate").Code);

    [Fact]
    public void SetupStartList_WorkEndToEndWithJson()
    {
        using var repo = new TempRepo();

        Assert.Equal(0, Run(repo.Root, string.Empty, "setup", "--json").Code);
        var start = Run(repo.Root, string.Empty, "start", "--type", "fix", "--name", "crash", "--title", "Crash on start", "--json");
        Assert.Equal(0, start.Code);
        var started = JsonNode.Parse(start.Out)!;
        Assert.Equal("fix/crash", started["data"]!["branch"]!.GetValue<string>());

        var list = JsonNode.Parse(Run(repo.Root, string.Empty, "list", "--json").Out)!;
        var workshops = list["data"]!["workshops"]!.AsArray();
        Assert.Single(workshops);
        Assert.Equal("Crash on start", workshops[0]!["title"]!.GetValue<string>());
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
