using Sforge.Core.Git;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>Verification results, the PR gate, and the PR body (T4-6, T4-7, W-08c).</summary>
public sealed class VerifyAndPrTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private readonly TempRepo _repo = new();
    private readonly string _worktree;
    private readonly GitRunner _git;

    public VerifyAndPrTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "panel", "Status panel", null, Now));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-panel");
        _git = new GitRunner(_worktree);
        var req = new Workshop(_worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req)
            .Replace("## Goal\n\n", "## Goal\n\nOperators see the device status at a glance.\n")
            .Replace("## Decisions\n\n", "## Decisions\n\n### layout\n- decision: One row per device.\n- why: Fits 20 devices.\n- by: developer\n\n")
            .Replace("## Acceptance\n\n",
                "## Acceptance\n\n### panel.rows\n- level: auto\n- steps:\n  1. a -> b\n\n### panel.led\n- level: manual\n- steps:\n  1. a -> b\n\n"));
        _repo.Commit(_git, "a.txt", "a", "feat: panel");
    }

    public void Dispose() => _repo.Dispose();

    private Outcome Record(string id, string result, string? by = null, string? note = null) =>
        VerifyResults.Record(_worktree, id, result, by, ".sforge/evidence/" + id, note, Now);

    [Fact]
    public void ManualCases_PassOnlyWithTheDeveloper()
    {
        Assert.Equal(ExitCodes.Error, Record("panel.led", "PASS").ExitCode);
        Assert.Equal(ExitCodes.Ok, Record("panel.led", "PASS", by: "developer").ExitCode);
        Assert.Equal(ExitCodes.Ok, Record("panel.led", "FAIL").ExitCode);
    }

    [Fact]
    public void Record_RejectsUnknownCasesAndResults()
    {
        Assert.Equal(ExitCodes.Error, Record("panel.none", "PASS").ExitCode);
        Assert.Equal(ExitCodes.Error, Record("panel.rows", "OK").ExitCode);
        Assert.Equal(ExitCodes.Error, Record("panel.rows", "PASS+NOTES").ExitCode);
    }

    [Fact]
    [Trait("AC", "verify.recorder-default")]
    public void Record_WithoutBy_NamesTheSession()
    {
        var outcome = Record("panel.rows", "PASS");

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("(by session)", outcome.Message);
        Assert.Equal("session", VerifyResults.Load(new Workshop(_worktree)).Results.Single().By);

        Record("panel.led", "PASS", by: "developer");
        PrCommands.Body(_worktree);
        var row = File.ReadAllLines(Path.Combine(_worktree, ".sforge", "pr-body.md")).Single(l => l.StartsWith("| `panel.rows`", StringComparison.Ordinal));
        Assert.Contains("| session |", row);
    }

    [Fact]
    [Trait("AC", "verify.recorder-values")]
    public void Record_AcceptsOnlyTheKnownRecorders()
    {
        Assert.Equal(ExitCodes.Ok, Record("panel.rows", "PASS", by: "verifier").ExitCode);
        Assert.Equal(ExitCodes.Ok, Record("panel.rows", "PASS", by: "Developer").ExitCode);
        Assert.Equal(["verifier", "developer"], VerifyResults.Load(new Workshop(_worktree)).Results.Select(r => r.By));

        var unknown = Record("panel.rows", "PASS", by: "bob");
        Assert.Equal(ExitCodes.Error, unknown.ExitCode);
        Assert.Contains("developer", unknown.Message);
        Assert.Contains("verifier", unknown.Message);
        Assert.Contains("session", unknown.Message);
        Assert.Equal(2, VerifyResults.Load(new Workshop(_worktree)).Results.Count);
    }

    [Fact]
    [Trait("AC", "verify.recorder-values")]
    public void ManualCases_StillPassOnlyWithTheDeveloper()
    {
        Assert.Equal(ExitCodes.Error, Record("panel.led", "PASS").ExitCode);
        Assert.Equal(ExitCodes.Error, Record("panel.led", "PASS", by: "session").ExitCode);
        Assert.Equal(ExitCodes.Ok, Record("panel.led", "PASS", by: "developer").ExitCode);
        Assert.Equal(ExitCodes.Ok, Record("panel.led", "FAIL").ExitCode);
        Assert.Equal("session", VerifyResults.Load(new Workshop(_worktree)).Results.Last().By);
    }

    [Fact]
    public void ThePrGate_NeedsEveryCasePassedAtHead()
    {
        Assert.Contains("no verification result", PrCommands.Check(_worktree).Message);

        Record("panel.rows", "PASS");
        Record("panel.led", "PASS", by: "developer");
        Assert.Equal(ExitCodes.Ok, PrCommands.Check(_worktree).ExitCode);

        // A later commit makes every result stale.
        _repo.Commit(_git, "b.txt", "b", "fix: tweak");
        var stale = PrCommands.Check(_worktree);
        Assert.Equal(ExitCodes.Error, stale.ExitCode);
        Assert.Contains("verify it again", stale.Message);

        Record("panel.rows", "PASS");
        Record("panel.led", "FAIL");
        Assert.Contains("'panel.led' is FAIL", PrCommands.Check(_worktree).Message);
    }

    [Fact]
    public void ThePrBody_HasWhyVerificationAndMarkedGaps()
    {
        Record("panel.rows", "PASS");
        Record("panel.led", "PASS", by: "developer");
        var evidence = Path.Combine(_worktree, ".sforge", "evidence", "panel.rows");
        Directory.CreateDirectory(evidence);
        File.WriteAllText(Path.Combine(evidence, "panel.png"), "png");

        var outcome = PrCommands.Body(_worktree);

        var body = File.ReadAllText(Path.Combine(_worktree, ".sforge", "pr-body.md"));
        Assert.Contains("Operators see the device status at a glance.", body);
        Assert.Contains("**layout**: One row per device. (developer: Fits 20 devices.)", body);
        Assert.Contains("| `panel.rows` | auto | PASS |", body);
        Assert.Contains("| `panel.led` | manual | PASS |", body);
        Assert.Contains("sforge: fill in", body);
        Assert.Contains("Task: `20261206-panel`", body);
        Assert.Contains("panel.png", outcome.Message);
        Assert.Contains("feat: Status panel", outcome.Message);
    }
}
