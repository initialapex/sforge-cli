using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class SpecCheckTests
{
    private const string GoodBody =
        """

        ## Goal

        The device list shows reconnected devices again.

        ## Decisions

        ### refresh-trigger
        - decision: Refresh on the Reconnected event.
        - why: The service knows the state; polling adds delay.
        - by: developer

        ## Acceptance

        ### device-list.reconnect-refresh
        - level: auto
        - review: no
        - given: One simulated device is connected.
        - steps:
          1. Disconnect -> shown Offline.
          2. Reconnect -> shown Online within 2 s.
        - evidence: DeviceListTests.Reconnect_RefreshesDeviceList

        ## Open

        <!-- Questions waiting for the developer. -->

        ## Progress

        """;

    private static ReqFile Req(string body) => ReqFile.Parse("---\nid: 20261206-x\nphase: spec\n---\n" + body);

    [Fact]
    public void AGoodSpec_Passes() => Assert.Empty(SpecCheck.Run(Req(GoodBody)));

    [Fact]
    public void Entries_AreParsedWithMultiLineFields()
    {
        var entry = ReqDocument.Section(Req(GoodBody).Body, "Acceptance")!.Entries.Single();

        Assert.Equal("device-list.reconnect-refresh", entry.Name);
        Assert.Equal("auto", entry.Field("level"));
        Assert.Contains("2. Reconnect", entry.Field("steps"));
    }

    [Fact]
    public void TheSkeleton_FailsUntilItIsFilledIn()
    {
        var skeleton = ReqFile.Parse(ReqFile.CreateSkeleton(TaskId.Create(new DateOnly(2026, 12, 6), "x"),
            TaskType.Feat, "x", "feat/x", "develop", DateTimeOffset.UnixEpoch));

        var problems = SpecCheck.Run(skeleton);

        Assert.Contains(problems, p => p.StartsWith("Goal is empty", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("Acceptance has no case", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("### offline-timeout\n- question: How long?\n", "## Open", "not answered")]
    [InlineData("### Device List Refresh\n- level: auto\n- steps:\n  1. a -> b\n", "## Acceptance", "is not an id")]
    [InlineData("### a.b\n- level: sometimes\n- steps:\n  1. a -> b\n", "## Acceptance", "needs '- level")]
    [InlineData("### a.b\n- level: auto\n- review: needed\n- steps:\n  1. a -> b\n", "## Acceptance", "waits for the developer")]
    [InlineData("### a.b\n- level: auto\n", "## Acceptance", "has no '- steps:'")]
    [InlineData("### choice\n- decision: X\n", "## Decisions", "needs both")]
    public void Problems_AreReported(string entry, string section, string expected)
    {
        var body = GoodBody.Replace(section + "\n", section + "\n\n" + entry + "\n");

        Assert.Contains(SpecCheck.Run(Req(body)), p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateCases_AreReported()
    {
        var body = GoodBody.Replace("## Open", "### device-list.reconnect-refresh\n- level: auto\n- steps:\n  1. a -> b\n\n## Open");
        Assert.Contains(SpecCheck.Run(Req(body)), p => p.Contains("appears twice", StringComparison.Ordinal));
    }

    [Fact]
    public void Phase_IsRewrittenInPlace()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        TaskService.Start(new StartOptions(repo.Root, "feat", "x", null, null, DateTimeOffset.UnixEpoch));
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "19700101-x");
        var workshop = new Workshop(worktree);
        File.WriteAllText(workshop.ReqPath, File.ReadAllText(workshop.ReqPath).Replace(
            "## Goal\n\n", "## Goal\n\nKeep this goal.\n"));

        Assert.Equal(ExitCodes.Ok, WorkshopCommands.SetPhase(worktree, "target").ExitCode);
        Assert.Equal(ExitCodes.Error, WorkshopCommands.SetPhase(worktree, "done").ExitCode);

        var req = ReqFile.Load(workshop.ReqPath);
        Assert.Equal("target", req.Phase);
        Assert.Contains("Keep this goal.", req.Body);
    }

    private const string StudyBody =
        """

        ## Goal

        Review the branch feat/parser and say what is risky.

        ## Decisions

        ## Open

        ## Progress

        """;

    private static ReqFile Typed(string type, string body) =>
        ReqFile.Parse($"---\nid: 20261216-x\ntype: {type}\nphase: plan\n---\n" + body);

    [Fact]
    [Trait("AC", "study-type.spec-gate")]
    public void AStudy_PassesWithoutAcceptance() => Assert.Empty(SpecCheck.Run(Typed("study", StudyBody)));

    [Fact]
    [Trait("AC", "study-type.spec-gate")]
    public void AFeat_StillNeedsAcceptance() =>
        Assert.Contains(SpecCheck.Run(Typed("feat", StudyBody)), p => p.Contains("Acceptance has no case", StringComparison.Ordinal));
}
