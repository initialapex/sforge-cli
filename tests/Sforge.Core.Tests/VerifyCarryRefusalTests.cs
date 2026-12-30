using System.Text.Json.Nodes;
using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>What <c>sforge verify carry</c> refuses; every refusal leaves the results as they are.</summary>
public sealed class VerifyCarryRefusalTests : VerifyCarryWorkshop
{
    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void AnAutoCaseOrOneWithoutALevel_IsRefused()
    {
        Assert.Contains("again", Refused(Auto, "--from", A, "--reason", Reason));

        EditReq($"### {Agent}\n- level: agent\n", $"### {Agent}\n");
        Assert.Contains("again", Refused(Agent, "--from", A, "--reason", Reason));
    }

    [Theory]
    [Trait("AC", "verify-carry.refusals")]
    [InlineData("FAIL")]
    [InlineData("INCONCLUSIVE")]
    public void ANewestResultThatIsNoPass_IsRefused(string result)
    {
        RecordNow(Agent, result, "verifier");
        Commit("c.txt");

        Refused(Agent, "--from", B, "--reason", Reason);
        Refused(Agent, "--from", A, "--reason", Reason);
    }

    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void ACaseWithoutAResultOrNotInTheReq_IsRefused()
    {
        EditReq("## Open", "### panel.new\n- level: agent\n- steps:\n  1. a -> b\n\n## Open");

        Refused("panel.new", "--from", A, "--reason", Reason);
        Refused("panel.none", "--from", A, "--reason", Reason);
    }

    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void AnythingButTheVerifiedCommitAsFullSha_IsRefused()
    {
        string[][] wrong = [["--from", B], [], ["--from"], ["--from", A[..7]], ["--from", "HEAD~1"]];
        foreach (var from in wrong)
        {
            Refused([Agent, "--reason", Reason, .. from]);
        }

        // The same sha in upper case names the same commit.
        MustCarry(Agent, A.ToUpperInvariant());
        Assert.Equal(A, Text(Stored(Agent)[^1]["carried"]!["verifiedCommit"]));
    }

    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void AVerifiedCommitThatHeadDoesNotContain_IsRefused()
    {
        Git.Run("reset", "-q", "--hard", A + "~1");
        Commit("rewritten.txt");

        Assert.Contains("ancestor", Refused(Agent, "--from", A, "--reason", Reason));
    }

    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void NoReason_IsRefused()
    {
        string[][] missing = [[], ["--reason"], ["--reason", ""], ["--reason", "  "]];
        foreach (var reason in missing)
        {
            Assert.Contains("--reason", Refused([Agent, "--from", A, .. reason]));
        }
    }

    [Fact]
    [Trait("AC", "verify-carry.at-head")]
    public void AResultThatCoversHead_IsNotCarried()
    {
        RecordNow(Agent, "PASS", "verifier");
        Assert.Contains("nothing to carry", Refused(Agent, "--from", B, "--reason", Reason));

        MustCarry(Manual, A);
        Assert.Contains("nothing to carry", Refused(Manual, "--from", A, "--reason", Reason));
    }
}
