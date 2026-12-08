using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

public class MeetRunRetryTests
{
    private static readonly MeetOptions Options = new(TimeSpan.FromMinutes(30), null);

    [Fact]
    public void Run_KeepsAFailedDeliveryForTheNextRun()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread("ui-ux");
        w.Post(MeetingWorkshop.Lead, thread, "ui-ux", "message", "Please start.", MeetingWorkshop.Now.AddMinutes(1));
        var failing = new ScriptedBackend(w, (_, _) => new TurnResult(TurnEnd.Failed, Detail: "Workspace not trusted."));

        var first = MeetRunner.Run(w.Worktree, thread, failing, Options, MeetingWorkshop.Lead);

        Assert.Equal(ExitCodes.Error, first.ExitCode);
        Assert.Contains("Workspace not trusted.", first.Message);
        var working = new ScriptedBackend(w, (_, _) => null);
        var second = MeetRunner.Run(w.Worktree, thread, working, Options, MeetingWorkshop.Lead);
        Assert.Equal(["ui-ux"], working.Turns.Select(t => t.Role.Name));
        Assert.Equal(StopReasons.Idle, MeetingWorkshop.DataOf(second)["stopReason"]!.GetValue<string>());
    }
}
