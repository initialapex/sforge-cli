namespace Sforge.Core.Tests;

/// <summary><c>sforge verify carry</c> refuses an option without a value instead of storing the next option as one.</summary>
public sealed class VerifyCarryOptionTests : VerifyCarryWorkshop
{
    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void AReasonSwallowingBy_IsRefused() =>
        Assert.Contains("--reason", Refused(Agent, "--from", A, "--reason", "--by", "verifier"));

    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void AReasonSwallowingCommit_IsRefused() =>
        Assert.Contains("--reason", Refused(Agent, "--from", A, "--reason", "--commit", B));

    [Fact]
    [Trait("AC", "verify-carry.refusals")]
    public void ByWithoutAValue_IsRefused() =>
        Assert.Contains("--by", Refused(Agent, "--from", A, "--reason", Reason, "--by"));
}
