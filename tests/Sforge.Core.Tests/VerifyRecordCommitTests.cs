using System.Diagnostics;
using System.Text.Json;
using Sforge.Cli;
using Sforge.Core.Git;
using Sforge.Core.Lessons;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>sforge verify record --commit</c>: a result counts for the commit that was inspected, and records that run at
/// the same time all stay.
/// </summary>
public sealed class VerifyRecordCommitTests : IDisposable
{
    private const int CaseCount = 8;
    private const int Stale = 4;
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

    private readonly TempRepo _repo = new();
    private readonly string _worktree;
    private readonly GitRunner _git;
    private readonly string _inspected;

    public VerifyRecordCommitTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "panel", "Status panel", null, Now));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-panel");
        _git = new GitRunner(_worktree);
        var req = new Workshop(_worktree).ReqPath;
        var cases = string.Concat(Enumerable.Range(1, CaseCount).Select(i => $"### panel.c{i}\n- level: manual\n- steps:\n  1. a -> b\n\n"));
        File.WriteAllText(req, File.ReadAllText(req).Replace("## Acceptance\n\n", "## Acceptance\n\n" + cases));
        _repo.Commit(_git, "a.txt", "a", "feat: panel");
        _inspected = Head();
    }

    public void Dispose() => _repo.Dispose();

    private string ResultsFile => VerifyResults.PathFor(new Workshop(_worktree));

    private string Head() => _git.Run("rev-parse", "HEAD").Output;

    private string CommitAnotherChange()
    {
        _repo.Commit(_git, "b.txt", "b", "fix: tweak");
        return Head();
    }

    private (int Code, string Out, string Err) Sforge(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run(args, new StringReader(string.Empty), stdout, stderr, _worktree);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private (int Code, string Out, string Err) Record(string result, params string[] more) =>
        Sforge(["verify", "record", "panel.c1", result, "--by", "developer", .. more]);

    private static JsonElement Data(string json) => JsonDocument.Parse(json).RootElement.GetProperty("data");

    [Fact]
    [Trait("AC", "verify-record.commit-matches")]
    public void TheInspectedCommitIsHead_RecordsTheResult()
    {
        Assert.Equal(ExitCodes.Ok, Record("PASS", "--commit", _inspected).Code);
        Assert.Equal(ExitCodes.Ok, Record("PASS", "--commit", _inspected.ToUpperInvariant()).Code);

        Assert.Equal([_inspected, _inspected], VerifyResults.Load(new Workshop(_worktree)).Results.Select(r => r.Commit));
    }

    [Fact]
    [Trait("AC", "verify-record.commit-stale")]
    public void HeadMovedSinceTheInspection_RefusesAndWritesNothing()
    {
        Assert.Equal(ExitCodes.Ok, Sforge("verify", "record", "panel.c2", "PASS", "--by", "developer").Code);
        var before = File.ReadAllText(ResultsFile);
        var head = CommitAnotherChange();

        var pass = Record("PASS", "--commit", _inspected, "--json");
        var fail = Record("FAIL", "--note", "wrong color", "--commit", _inspected);

        Assert.Equal(Stale, pass.Code);
        Assert.Equal(Stale, JsonDocument.Parse(pass.Out).RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("head-moved", Data(pass.Out).GetProperty("reason").GetString());
        Assert.Equal("panel.c1", Data(pass.Out).GetProperty("caseId").GetString());
        Assert.Equal(_inspected, Data(pass.Out).GetProperty("expected").GetString());
        Assert.Equal(head, Data(pass.Out).GetProperty("head").GetString());
        Assert.Equal(Stale, fail.Code);
        Assert.Empty(fail.Out);
        Assert.NotEmpty(fail.Err);
        Assert.Equal(before, File.ReadAllText(ResultsFile));
        Assert.Empty(LessonStore.Load(LessonStore.FileFor(LessonsEnvironment.Root, _repo.Root)));
        Assert.Contains("'panel.c1' has no verification result", PrCommands.Check(_worktree).Message);
    }

    [Fact]
    [Trait("AC", "verify-record.commit-malformed")]
    public void AnythingButAFullSha_IsRefused()
    {
        string[][] malformed = [["--commit", _inspected[..7]], ["--commit", "HEAD"], ["--commit", ""], ["--commit"]];

        foreach (var option in malformed)
        {
            var (code, _, err) = Record("PASS", option);

            Assert.True(code == ExitCodes.Error, $"'{string.Join(' ', option)}' gave exit code {code}.");
            Assert.Contains("full", err);
        }

        var json = Record("PASS", "--json", "--commit", _inspected[..7]).Out;
        Assert.DoesNotContain("head-moved", json);
        Assert.False(File.Exists(ResultsFile));
    }

    [Fact]
    [Trait("AC", "verify-record.commit-omitted")]
    public void WithoutTheOption_TheResultCountsForHeadAsBefore()
    {
        var head = CommitAnotherChange();

        var (code, output, _) = Record("PASS", "--json");

        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal(["caseId", "result", "commit"], Data(output).EnumerateObject().Select(p => p.Name));
        Assert.Equal(head, Data(output).GetProperty("commit").GetString());
        Assert.Equal(head, VerifyResults.Load(new Workshop(_worktree)).Results.Single().Commit);
        Assert.Contains("--commit <sha>", Sforge("verify", "--help").Out);
    }

    [Fact]
    [Trait("AC", "verify-record.concurrent")]
    public async Task RecordsAtTheSameTime_AllStay()
    {
        for (var round = 0; round < 5; round++)
        {
            File.Delete(ResultsFile);
            var writers = Enumerable.Range(1, CaseCount)
                .Select(i => StartSforge("verify", "record", $"panel.c{i}", "PASS", "--by", "developer")).ToList();
            var all = Task.WhenAll(writers);
            do
            {
                var (listCode, listOutput) = await StartSforge("verify", "list");
                Assert.True(listCode == ExitCodes.Ok, listOutput);
            }
            while (!all.IsCompleted);

            Assert.All(await all, w => Assert.True(w.Code == ExitCodes.Ok, w.Output));
            Assert.Equal(
                Enumerable.Range(1, CaseCount).Select(i => $"panel.c{i}"),
                VerifyResults.Load(new Workshop(_worktree)).Results.Select(r => r.Case).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    [Trait("AC", "verify-record.concurrent")]
    public void AnotherProcessKeepsTheLock_FailsAndWritesNothing()
    {
        var lockFile = Path.Combine(new Workshop(_worktree).LocalFolder, VerifyResults.LockFileName);
        using var held = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var (code, _, err) = Record("PASS");

        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains("another process", err);
        Assert.False(File.Exists(ResultsFile));
    }

    /// <summary>Runs the sforge.exe that the build places next to the tests.</summary>
    private async Task<(int Code, string Output)> StartSforge(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "sforge.exe"), args)
        {
            WorkingDirectory = _worktree,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }
}
