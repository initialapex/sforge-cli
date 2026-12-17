using Sforge.Cli;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// Help on the command line: <c>--help</c>, <c>-h</c>, and <c>help &lt;command&gt;</c> print usage and never run the
/// command. Every test runs in a throwaway folder, so a command that does run touches nothing real.
/// </summary>
public sealed class CliHelpTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sforge-help-" + Guid.NewGuid().ToString("N"));

    public CliHelpTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless.
        }
    }

    private static (int Code, string Out, string Err) Run(string cwd, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run(args, new StringReader(string.Empty), stdout, stderr, cwd);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    [Trait("AC", "cli.help-never-runs")]
    public void SetupHelp_DeploysNothing()
    {
        using var repo = new TempRepo();

        var (code, output, error) = Run(repo.Root, "setup", "--help");

        Assert.True(code == 0, error);
        Assert.Contains("setup [--repo <folder>]", output);
        Assert.False(repo.Git.TryRun("config", "--get", "core.hooksPath").Success, "setup --help set core.hooksPath");
        Assert.False(repo.Git.TryRun("rev-parse", "--verify", "--quiet", "refs/heads/chore/sforge-setup").Success,
            "setup --help started the setup workshop");
    }

    [Fact]
    [Trait("AC", "cli.help-never-runs")]
    public void TargetHelp_InAWorkshop_CommitsNothing()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        TaskService.Start(new StartOptions(repo.Root, "feat", "calc", null, null, new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero)));
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "20261208-calc");
        var reqPath = new Workshop(worktree).ReqPath;
        File.WriteAllText(reqPath, File.ReadAllText(reqPath).Replace("## Acceptance\n\n",
            "## Acceptance\n\n### calc.add\n- level: auto\n- steps:\n  1. Add(2, 3) -> 5\n\n"));
        var git = new Sforge.Core.Git.GitRunner(worktree);
        var head = git.Run("rev-parse", "HEAD").Output;
        var phase = ReqFile.Load(reqPath).Phase;

        var (code, output, error) = Run(worktree, "target", "--help");

        Assert.True(code == 0, error);
        Assert.Contains("target ", output);
        Assert.Equal(head, git.Run("rev-parse", "HEAD").Output);
        Assert.Equal(phase, ReqFile.Load(reqPath).Phase);
    }

    [Theory]
    [Trait("AC", "cli.help-never-runs")]
    [InlineData("close <id>", "close", "-h")]
    [InlineData("start --type <type>", "start", "--help")]
    [InlineData("lessons list [--task <id>]", "lessons", "list", "--help")]
    public void OtherCommands_PrintTheirUsageOnly(string usage, params string[] args)
    {
        var (code, output, error) = Run(_folder, args);

        Assert.True(code == 0, error);
        Assert.Contains(usage, output);
        Assert.Equal(string.Empty, error);
    }

    [Fact]
    [Trait("AC", "cli.help-per-command")]
    public void LockHelp_ShowsOnlyTheLockLines()
    {
        var (code, output, error) = Run(_folder, "lock", "--help");

        Assert.True(code == 0, error);
        Assert.Contains("lock check [--staged|--head]", output);
        Assert.Contains("Compare locked tests with the target commit", output);
        Assert.DoesNotContain("setup [--repo", output);
        Assert.DoesNotContain("Hook entry points", output);
    }

    [Fact]
    [Trait("AC", "cli.help-per-command")]
    public void HelpCommand_PrintsWhatTheHelpOptionPrints()
    {
        var byCommand = Run(_folder, "help", "target");
        var byOption = Run(_folder, "target", "--help");

        Assert.Equal(0, byCommand.Code);
        Assert.Equal(0, byOption.Code);
        Assert.Contains("Check, run, and commit the target tests", byCommand.Out);
        Assert.Equal(byOption.Out, byCommand.Out);
    }

    [Fact]
    [Trait("AC", "cli.help-per-command")]
    public void HelpOption_Alone_PrintsTheWholeUsage_AndAnUnknownCommandStaysAnError()
    {
        var whole = Run(_folder, "--help");
        Assert.Equal(0, whole.Code);
        Assert.Contains("setup [--repo <folder>]", whole.Out);
        Assert.Contains("Hook entry points", whole.Out);

        var unknown = Run(_folder, "nosuch", "--help");
        Assert.Equal(ExitCodes.Usage, unknown.Code);
        Assert.Contains("Unknown command 'nosuch'.", unknown.Err);
    }

    [Fact]
    [Trait("AC", "cli.help-names-prereleases")]
    public void ReleaseHelp_NamesThePreReleasesSetting()
    {
        var whole = Run(_folder, "help");
        var release = Run(_folder, "help", "release");

        Assert.Equal(0, whole.Code);
        Assert.Equal(0, release.Code);
        Assert.Contains("preReleases", whole.Out, StringComparison.Ordinal);
        Assert.Contains("preReleases", release.Out, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "cli.study-usage")]
    public void Help_NamesTheStudyCommands()
    {
        var (code, output, error) = Run(_folder, "--help");

        Assert.True(code == 0, error);
        Assert.Contains("[--at <ref>]", output);
        Assert.Contains("add \"<text>\" [--after <", output);
        Assert.Contains("check report", output);
        Assert.Contains("Types: feat, fix, refactor, perf, docs, hotfix, chore, study.", output);
    }
}
