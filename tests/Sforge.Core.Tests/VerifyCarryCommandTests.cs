using System.Text.Json.Nodes;
using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>What <c>sforge verify carry</c> writes, and what stays readable afterwards.</summary>
public sealed class VerifyCarryCommandTests : VerifyCarryWorkshop
{
    [Fact]
    [Trait("AC", "verify-carry.agent")]
    public void AnAgentCase_IsCarriedToHeadWithTheValuesOfTheRealCheck()
    {
        MustCarry(Agent, A);

        var stored = Stored(Agent);
        Assert.Equal(2, stored.Length);
        Assert.Equal(A, Text(stored[0]["commit"]));
        var carried = stored[1];
        Assert.Equal(B, Text(carried["commit"]));
        Assert.Equal("verifier", Text(carried["by"]));
        Assert.Equal("PASS+NOTES", Text(carried["result"]));
        Assert.Equal(".sforge/evidence/" + Agent, Text(carried["evidence"]));
        Assert.Equal("2 px off", Text(carried["note"]));
        Assert.Equal(A, Text(carried["carried"]!["verifiedCommit"]));
        Assert.Equal(VerifiedAt, At(carried["carried"]!["verifiedAt"]));
        Assert.Equal(Reason, Text(carried["carried"]!["reason"]));
        Assert.Equal("session", Text(carried["carried"]!["by"]));
    }

    [Fact]
    [Trait("AC", "verify-carry.agent")]
    public void By_NamesWhoCarriedIt()
    {
        MustCarry(Agent, A, "--by", "verifier");
        Assert.Equal("verifier", Text(Stored(Agent)[^1]["carried"]!["by"]));

        Refused(Manual, "--from", A, "--reason", Reason, "--by", "bob");
    }

    [Fact]
    [Trait("AC", "verify-carry.manual")]
    public void AManualCaseTheDeveloperPassed_IsCarriedByTheVerifier()
    {
        MustCarry(Manual, A, "--by", "verifier");

        var carried = Stored(Manual)[^1];
        Assert.Equal("developer", Text(carried["by"]));
        Assert.Equal("verifier", Text(carried["carried"]!["by"]));
        Assert.DoesNotContain($"'{Manual}'", PrCommands.Check(Worktree).Message);
    }

    [Fact]
    [Trait("AC", "verify-carry.manual")]
    public void AManualCaseSomeoneElsePassed_IsRefused()
    {
        EditReq($"### {Agent}\n- level: agent", $"### {Agent}\n- level: manual");

        Assert.Contains("developer", Refused(Agent, "--from", A, "--reason", Reason, "--by", "developer"));
    }

    [Fact]
    [Trait("AC", "verify-carry.chain")]
    public void CarriedTwice_KeepsTheCommitOfTheRealCheck()
    {
        MustCarry(Agent, A);
        var c = Commit("c.txt");

        Assert.Contains(A, Refused(Agent, "--from", B, "--reason", Reason));
        var (code, text) = Sforge("verify", "carry", Agent, "--from", A, "--reason", "Second reason");

        Assert.True(code == 0, text);
        var carried = Stored(Agent)[^1];
        Assert.Equal(c, Text(carried["commit"]));
        Assert.Equal(A, Text(carried["carried"]!["verifiedCommit"]));
        Assert.Equal(VerifiedAt, At(carried["carried"]!["verifiedAt"]));
        Assert.Equal("Second reason", Text(carried["carried"]!["reason"]));
    }

    [Fact]
    [Trait("AC", "verify-carry.head-moved")]
    public void TheInspectedCommit_MustStillBeHead()
    {
        var before = File.ReadAllText(ResultsFile);
        var moved = StudyWorkspace.RunJson(Worktree, "verify", "carry", Agent, "--from", A, "--reason", Reason, "--commit", A);
        Assert.Equal(Stale, moved["exitCode"]!.GetValue<int>());
        Assert.Equal("head-moved", Text(moved["data"]!["reason"]));
        Assert.Equal(before, File.ReadAllText(ResultsFile));

        Refused(Agent, "--from", A, "--reason", Reason, "--commit", B[..7]);
        Refused(Agent, "--from", A, "--reason", Reason, "--commit");

        MustCarry(Agent, A, "--commit", B);
    }

    [Fact]
    [Trait("AC", "verify-carry.old-file")]
    public void AFileWithoutTheNewField_IsReadAndItsResultsCanBeCarried()
    {
        File.WriteAllText(ResultsFile,
            $$"""
            {
              "version": 1,
              "results": [
                { "case": "{{Agent}}", "level": "agent", "result": "PASS", "commit": "{{A}}", "by": "verifier", "evidence": "e", "note": null, "recordedAt": "2026-12-06T09:30:00+08:00" },
                { "case": "{{Manual}}", "level": "manual", "result": "PASS", "commit": "{{A}}", "by": "developer", "evidence": null, "note": "ok", "recordedAt": "2026-12-06T09:31:00+08:00" }
              ]
            }
            """);

        var latest = CaseOf(List(), Agent)["latest"]!;
        Assert.Equal("PASS", Text(latest["result"]));
        Assert.Equal(A, Text(latest["commit"]));
        Assert.Equal("verifier", Text(latest["by"]));
        Assert.Equal("e", Text(latest["evidence"]));
        Assert.Equal(VerifiedAt, At(latest["recordedAt"]));
        Assert.Null(latest["carried"]);

        MustCarry(Agent, A);
        Assert.Equal(VerifiedAt, At(Stored(Agent)[^1]["carried"]!["verifiedAt"]));
        Assert.Equal(A, Text(Stored(Agent)[0]["commit"]));
        Assert.Equal("ok", Text(Assert.Single(Stored(Manual))["note"]));
    }

    [Fact]
    [Trait("AC", "verify-carry.archive")]
    public void TheArchive_KeepsWhereACarriedResultComesFrom()
    {
        MustCarry(Agent, A);
        var id = StudyWorkspace.IdOf(Worktree);
        var abandon = StudyWorkspace.Run(Root, "abandon", id, "--reason", "dropped", "--yes");
        Assert.True(abandon.Code == 0, abandon.Out + abandon.Err);

        var show = StudyWorkspace.RunJson(Root, "archive", "show", id);

        var carried = CaseOf(show["data"]!["verify"]!, Agent)["latest"]!["carried"]!;
        Assert.Equal(A, Text(carried["verifiedCommit"]));
        Assert.Equal(Reason, Text(carried["reason"]));
    }

    [Fact]
    [Trait("AC", "verify-carry.help")]
    public void Help_ListsTheCommandAndItsOptions()
    {
        foreach (var args in new[] { new[] { "help" }, ["verify", "--help"] })
        {
            var (code, text) = Sforge(args);

            Assert.Equal(0, code);
            Assert.Contains("verify carry <case> --from <full sha> --reason \"...\" [--by developer|verifier|session] [--commit <sha>]", text);
        }
    }
}
