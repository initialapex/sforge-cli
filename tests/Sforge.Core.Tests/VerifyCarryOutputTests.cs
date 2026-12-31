using System.Text.Json.Nodes;
using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>How <c>verify list</c>, <c>check pr</c>, and <c>pr body</c> show a carried case.</summary>
public sealed class VerifyCarryOutputTests : VerifyCarryWorkshop
{
    [Fact]
    [Trait("AC", "verify-carry.level-changed")]
    public void ACarriedCaseThatBecomesAuto_MustRunAtHead()
    {
        MustCarry(Agent, A);
        EditReq($"### {Agent}\n- level: agent", $"### {Agent}\n- level: auto");

        var item = CaseOf(List(), Agent);
        Assert.False(item["ok"]!.GetValue<bool>());
        Assert.Contains("again", Text(item["problem"]));
        Assert.Contains(Text(item["problem"])!, PrCommands.Check(Worktree).Message);
    }

    [Fact]
    [Trait("AC", "verify-carry.list")]
    public void VerifyListJson_TellsCarriedFromVerifiedAtHead()
    {
        MustCarry(Agent, A);
        RecordNow(Auto, "PASS", "verifier");

        var view = List();

        foreach (var id in new[] { Agent, Auto })
        {
            Assert.True(CaseOf(view, id)["atHead"]!.GetValue<bool>());
            Assert.True(CaseOf(view, id)["ok"]!.GetValue<bool>());
        }

        var carried = CaseOf(view, Agent)["latest"]!["carried"]!;
        Assert.Equal(A, Text(carried["verifiedCommit"]));
        Assert.Equal(Reason, Text(carried["reason"]));
        var auto = CaseOf(view, Auto)["latest"]!.AsObject();
        Assert.True(auto.ContainsKey("carried"));
        Assert.Null(auto["carried"]);

        int Count(string name) => view["summary"]![name]!.GetValue<int>();
        Assert.Equal(1, Count("carried"));
        Assert.Equal(2, Count("ok"));
        Assert.Equal(1, Count("outdated"));
        Assert.Equal(Count("total"), Count("ok") + Count("unverified") + Count("failed") + Count("outdated") + Count("needsDeveloper"));
    }

    [Fact]
    [Trait("AC", "verify-carry.list")]
    public void VerifyListText_NamesOnlyTheCarriedCases()
    {
        MustCarry(Agent, A);
        RecordNow(Auto, "PASS", "verifier");
        RecordNow(Manual, "PASS", "developer");

        var (_, text) = Sforge("verify", "list");

        var line = Assert.Single(text.Split('\n'), l => l.Contains(Agent));
        Assert.Contains(A[..7], line);
        Assert.Contains(Reason, line);
        Assert.DoesNotContain(Auto, text);
        Assert.DoesNotContain(Manual, text);
    }

    [Fact]
    [Trait("AC", "verify-carry.list")]
    public void ALaterCommit_OutdatesACarriedResultToo()
    {
        MustCarry(Agent, A);
        Commit("c.txt");

        var view = List();

        Assert.False(CaseOf(view, Agent)["ok"]!.GetValue<bool>());
        Assert.Contains("verify it again", Text(CaseOf(view, Agent)["problem"]));
        Assert.Equal(0, view["summary"]!["carried"]!.GetValue<int>());
    }

    [Fact]
    [Trait("AC", "verify-carry.check-pr")]
    public void CheckPr_OpensAndListsTheCarriedCases()
    {
        MustCarry(Agent, A, "--by", "verifier");
        MustCarry(Manual, A);
        RecordNow(Auto, "PASS", "verifier");

        var result = StudyWorkspace.RunJson(Worktree, "check", "pr");

        var message = Text(result["message"])!;
        Assert.True(result["exitCode"]!.GetValue<int>() == 0, message);
        Assert.StartsWith("The PR may open.", message);
        Assert.DoesNotContain(Auto, message);
        foreach (var (id, by) in new[] { (Agent, "verifier"), (Manual, "session") })
        {
            var line = Assert.Single(message.Split('\n'), l => l.Contains(id));
            Assert.Contains(A[..7], line);
            Assert.Contains(by, line);
            Assert.Contains(Reason, line);
        }

        var data = result["data"]!["carried"]!.AsArray();
        Assert.Equal([Agent, Manual], data.Select(c => Text(c!["id"])));
        Assert.All(data, c => Assert.Equal(A, Text(c!["verifiedCommit"])));
        Assert.All(data, c => Assert.Equal(Reason, Text(c!["reason"])));
        Assert.Equal(["verifier", "session"], data.Select(c => Text(c!["by"])));
    }

    [Fact]
    [Trait("AC", "verify-carry.check-pr")]
    public void CheckPr_WithoutCarriedCases_SaysWhatItSaidBefore()
    {
        RecordNow(Agent, "PASS", "verifier");
        RecordNow(Manual, "PASS", "developer");
        RecordNow(Auto, "PASS", "verifier");

        var result = StudyWorkspace.RunJson(Worktree, "check", "pr");

        Assert.Equal("The PR may open.", Text(result["message"]));
        Assert.Empty(result["data"]!["carried"]!.AsArray());
    }

    private string[] PrBody()
    {
        Assert.Equal(ExitCodes.Ok, PrCommands.Body(Worktree).ExitCode);
        return File.ReadAllLines(Path.Combine(Worktree, ".sforge", "pr-body.md"));
    }

    [Fact]
    [Trait("AC", "verify-carry.pr-body")]
    public void PrBody_MarksCarriedRowsAndListsTheirReasons()
    {
        var (code, text) = Sforge("verify", "carry", Agent, "--from", A, "--by", "verifier", "--reason", "Only the export changed.\r\nThe panel does not use it.");
        Assert.True(code == 0, text);
        MustCarry(Manual, A);
        RecordNow(Auto, "PASS", "verifier");

        var body = PrBody();

        string Row(string id) => Assert.Single(body, l => l.StartsWith($"| `{id}` |", StringComparison.Ordinal));
        Assert.Contains("| PASS (carried) |", Row(Manual));
        Assert.Contains($"| {A[..7]} | developer |", Row(Manual));
        Assert.Contains("| PASS+NOTES (carried): 2 px off |", Row(Agent));
        Assert.Contains($"| {A[..7]} |", Row(Agent));
        Assert.DoesNotContain("carried", Row(Auto));
        Assert.Contains($"| {B[..7]} |", Row(Auto));

        string Item(string id) => Assert.Single(body, l => l.StartsWith("- ", StringComparison.Ordinal) && l.Contains($"`{id}`"));
        Assert.Contains(A[..7], Item(Agent));
        Assert.Contains("verifier", Item(Agent));
        Assert.Contains("Only the export changed. The panel does not use it.", Item(Agent));
        Assert.Contains(A[..7], Item(Manual));
        Assert.Contains("session", Item(Manual));
        Assert.Contains(Reason, Item(Manual));
        Assert.DoesNotContain(body, l => l.StartsWith("- ", StringComparison.Ordinal) && l.Contains($"`{Auto}`"));

        // Without a carried case the list is gone.
        RecordNow(Agent, "PASS", "verifier");
        RecordNow(Manual, "PASS", "developer");
        Assert.DoesNotContain(PrBody(), l => l.Contains("carried", StringComparison.OrdinalIgnoreCase));
    }
}
