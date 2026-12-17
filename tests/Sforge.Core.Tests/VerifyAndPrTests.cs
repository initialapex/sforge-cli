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
    [Trait("AC", "verify-list.cases")]
    public void VerifyList_ShowsEachCaseWithItsNewestResultAgainstHead()
    {
        var req = new Workshop(_worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req).Replace("## Open",
            "### panel.colors\n- level: auto\n- steps:\n  1. a -> b\n\n### panel.size\n- level: auto\n- steps:\n  1. a -> b\n\n## Open"));
        Record("panel.led", "PASS", by: "developer");
        var earlier = _git.Run("rev-parse", "HEAD").Output;
        _repo.Commit(_git, "b.txt", "b", "fix: tweak");
        Record("panel.colors", "PASS");
        Record("panel.size", "FAIL");
        var head = _git.Run("rev-parse", "HEAD").Output;

        var stdout = new StringWriter();
        var code = Sforge.Cli.Program.Run(["verify", "list", "--json"], new StringReader(string.Empty), stdout, new StringWriter(), _worktree);

        Assert.Equal(ExitCodes.Ok, code);
        var data = System.Text.Json.Nodes.JsonNode.Parse(stdout.ToString())!["data"]!;
        Assert.Equal(head, data["head"]!.GetValue<string>());
        var cases = data["cases"]!.AsArray().ToDictionary(c => c!["id"]!.GetValue<string>(), c => c!);
        Assert.Equal(["panel.rows", "panel.led", "panel.colors", "panel.size"], data["cases"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));

        Assert.Null(cases["panel.rows"]["latest"]);
        Assert.False(cases["panel.rows"]["atHead"]!.GetValue<bool>());
        Assert.False(cases["panel.rows"]["ok"]!.GetValue<bool>());
        Assert.Equal("'panel.rows' has no verification result.", cases["panel.rows"]["problem"]!.GetValue<string>());

        Assert.Equal("manual", cases["panel.led"]["level"]!.GetValue<string>());
        Assert.Equal("PASS", cases["panel.led"]["latest"]!["result"]!.GetValue<string>());
        Assert.Equal(earlier, cases["panel.led"]["latest"]!["commit"]!.GetValue<string>());
        Assert.Equal("developer", cases["panel.led"]["latest"]!["by"]!.GetValue<string>());
        Assert.Equal(".sforge/evidence/panel.led", cases["panel.led"]["latest"]!["evidence"]!.GetValue<string>());
        Assert.NotNull(cases["panel.led"]["latest"]!["recordedAt"]);
        Assert.False(cases["panel.led"]["atHead"]!.GetValue<bool>());
        Assert.False(cases["panel.led"]["ok"]!.GetValue<bool>());
        Assert.Contains("verify it again", cases["panel.led"]["problem"]!.GetValue<string>());

        Assert.True(cases["panel.colors"]["atHead"]!.GetValue<bool>());
        Assert.True(cases["panel.colors"]["ok"]!.GetValue<bool>());
        Assert.Null(cases["panel.colors"]["problem"]);

        Assert.True(cases["panel.size"]["atHead"]!.GetValue<bool>());
        Assert.False(cases["panel.size"]["ok"]!.GetValue<bool>());
        Assert.Equal("'panel.size' is FAIL.", cases["panel.size"]["problem"]!.GetValue<string>());

        var summary = data["summary"]!;
        Assert.Equal(4, summary["total"]!.GetValue<int>());
        Assert.Equal(1, summary["ok"]!.GetValue<int>());
        Assert.Equal(1, summary["unverified"]!.GetValue<int>());
        Assert.Equal(1, summary["failed"]!.GetValue<int>());
        Assert.Equal(1, summary["outdated"]!.GetValue<int>());

        // check pr says the same about each case.
        var gate = PrCommands.Check(_worktree).Message;
        foreach (var problem in cases.Values.Select(c => c["problem"]).OfType<System.Text.Json.Nodes.JsonNode>())
        {
            Assert.Contains(problem.GetValue<string>(), gate);
        }
    }

    [Fact]
    public void ACaseMadeManualAfterASessionPassedIt_NeedsTheDeveloper()
    {
        Record("panel.rows", "PASS");
        var req = new Workshop(_worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req).Replace("### panel.rows\n- level: auto", "### panel.rows\n- level: manual"));

        var outcome = VerifyList.Run(_worktree);

        var view = (VerifyListView)outcome.Data!;
        var rows = view.Cases.Single(c => c.Id == "panel.rows");
        Assert.False(rows.Ok);
        Assert.Equal("manual", rows.Level);
        Assert.Equal("'panel.rows' is manual and needs the developer's confirmation.", rows.Problem);
        Assert.Equal(1, view.Summary.NeedsDeveloper);
        Assert.Equal(view.Summary.Total,
            view.Summary.Ok + view.Summary.Unverified + view.Summary.Failed + view.Summary.Outdated + view.Summary.NeedsDeveloper);
        Assert.Contains(rows.Problem!, PrCommands.Check(_worktree).Message);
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
