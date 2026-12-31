using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

/// <summary>The stop reason of a meet run whose last asked role does not finish its turn (failure-stop).</summary>
public class MeetRunLastRoleTests
{
    private const string First = "ui-ux";
    private const string Last = "implementer";

    [Theory]
    [Trait("AC", "meeting.collect-interrupted")]
    [InlineData(TurnEnd.Failed, false, StopReasons.Failed)]
    [InlineData(TurnEnd.Timeout, false, StopReasons.Timeout)]
    [InlineData(TurnEnd.Blocked, false, StopReasons.Blocked)]
    [InlineData(TurnEnd.Failed, true, StopReasons.Lead)]
    [InlineData(TurnEnd.Timeout, true, StopReasons.Lead)]
    [InlineData(TurnEnd.Blocked, true, StopReasons.Lead)]
    public void Run_NamesTheBadEndUnlessTheLastRoleAnswered(TurnEnd end, bool answers, string reason)
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Last);
        w.Post(MeetingWorkshop.Lead, thread, $"{First},{Last}", "question", "What is missing?", MeetingWorkshop.Now.AddMinutes(1));

        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, _) =>
        {
            if (turn.Role.Name == First || answers)
            {
                backend!.Post(turn, "lead", "message", "Answer of " + turn.Role.Name);
            }

            return turn.Role.Name == Last ? new TurnResult(end, "session-2", Detail: "Workspace not trusted.") : null;
        });
        var outcome = MeetRunner.Run(w.Worktree, thread, backend, new MeetOptions(TimeSpan.FromMinutes(30), null), MeetingWorkshop.Lead);

        Assert.Equal([First, Last], backend.Turns.Select(t => t.Role.Name));
        Assert.Equal(reason, MeetingWorkshop.DataOf(outcome)["stopReason"]!.GetValue<string>());
        Assert.Contains("Answer of " + First, outcome.Message);
        // The bad end is named even when the answer gives the reason.
        Assert.Contains("session-2", outcome.Message);
    }
}
