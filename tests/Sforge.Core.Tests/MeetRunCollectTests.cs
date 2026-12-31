using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

/// <summary>One meet run collects the answer of every role that the lead asked.</summary>
public class MeetRunCollectTests
{
    private const string First = "ui-ux";
    private const string Second = "implementer";
    private const string Third = "verifier";

    private static readonly MeetOptions Options = new(TimeSpan.FromMinutes(30), null);

    [Theory]
    [Trait("AC", "meeting.collect-answers")]
    [InlineData(true)]
    [InlineData(false)]
    public void Run_StopsAfterEveryAskedRoleAnswered(bool inOneMessage)
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Second, Third);
        string[] asked = inOneMessage ? [$"{First},{Second},{Third}"] : [First, Second, Third];
        for (var i = 0; i < asked.Length; i++)
        {
            Ask(w, thread, asked[i], i + 1);
        }

        var backend = Play(w, (b, turn) => b.Post(turn, "lead", "message", "Answer of " + turn.Role.Name));
        var outcome = Run(w, thread, backend);

        Assert.Equal([First, Second, Third], Woken(backend));
        Assert.Equal(StopReasons.Lead, Reason(outcome));
        Assert.All([First, Second, Third], r => Assert.Contains("Answer of " + r, outcome.Message));
        Assert.Equal(3, MeetingWorkshop.DataOf(outcome)["messages"]!.AsArray().Count);

        // Asked alone, a role stops the run as before.
        Ask(w, thread, Second, 200);
        var alone = Play(w, (b, turn) => b.Post(turn, "lead", "message", "Alone."));
        Assert.Equal(StopReasons.Lead, Reason(Run(w, thread, alone)));
        Assert.Equal([Second], Woken(alone));
    }

    [Fact]
    [Trait("AC", "meeting.collect-answers")]
    public void Run_GoesOnPastARoleThatStaysSilent()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Second, Third);
        Ask(w, thread, $"{First},{Second},{Third}", 1);

        var backend = Play(w, (b, turn) =>
        {
            if (turn.Role.Name == Second)
            {
                ThreadCommands.Read(w.Worktree, turn.ThreadId, true, MeetingWorkshop.AsRole(Second));
                return;
            }

            b.Post(turn, "lead", "message", "Answer of " + turn.Role.Name);
        });
        var outcome = Run(w, thread, backend);

        Assert.Equal([First, Second, Third], Woken(backend));
        Assert.Equal(StopReasons.Lead, Reason(outcome));
        Assert.Equal([Second], MeetingWorkshop.DataOf(outcome)["readWithoutAnswer"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Contains($"{Second} read its messages but posted nothing", outcome.Message);
    }

    [Fact]
    [Trait("AC", "meeting.collect-questions")]
    public void Run_CollectsEveryQuestionForTheDeveloper()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Second, Third);
        Ask(w, thread, $"{First},{Second},{Third}", 1);

        var backend = Play(w, (b, turn) =>
        {
            var toDeveloper = turn.Role.Name == Second;
            b.Post(turn, toDeveloper ? "developer" : "lead", toDeveloper ? "message" : "decision-request", "Question of " + turn.Role.Name);
        });
        var outcome = Run(w, thread, backend);

        Assert.Equal([First, Second, Third], Woken(backend));
        Assert.Equal(StopReasons.DecisionRequest, Reason(outcome));
        var data = MeetingWorkshop.DataOf(outcome);
        var ids = data["messages"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(3, ids.Count);
        Assert.Equal(ids[0], data["decisionRequest"]!.GetValue<string>());
        // The notes come before the list of the new messages.
        var notes = outcome.Message[..outcome.Message.IndexOf("New messages:", StringComparison.Ordinal)];
        Assert.All(ids, id => Assert.Contains(id, notes));
    }

    [Fact]
    [Trait("AC", "meeting.collect-questions")]
    public void Run_PutsTheDeveloperBeforeTheLeadInItsReason()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Second, Third);
        Ask(w, thread, $"{First},{Second},{Third}", 1);

        var backend = Play(w, (b, turn) => b.Post(turn, turn.Role.Name == Second ? "developer" : "lead", "message", "Hello."));
        var outcome = Run(w, thread, backend);

        Assert.Equal([First, Second, Third], Woken(backend));
        Assert.Equal(StopReasons.Developer, Reason(outcome));
    }

    [Fact]
    [Trait("AC", "meeting.collect-role-talk")]
    public void Run_LeavesTheTalkOfRolesForTheNextRun()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Second, Third);
        Ask(w, thread, $"{First},{Second}", 1);

        var backend = Play(w, (b, turn) =>
        {
            b.Post(turn, "lead", "message", "Answer of " + turn.Role.Name);
            if (turn.Role.Name == First)
            {
                b.Post(turn, Third, "question", "Can you check this?");
            }
        });
        var outcome = Run(w, thread, backend);

        Assert.Equal([First, Second], Woken(backend));
        Assert.Equal(StopReasons.Lead, Reason(outcome));

        var next = Play(w, (b, turn) => b.Post(turn, "lead", "message", "Checked."));
        Run(w, thread, next);
        Assert.Equal([Third], Woken(next));
    }

    [Theory]
    [Trait("AC", "meeting.collect-interrupted")]
    [InlineData(TurnEnd.Failed, "failed")]
    [InlineData(TurnEnd.Timeout, "timeout")]
    [InlineData(TurnEnd.Blocked, "blocked")]
    public void Run_StopsAtOnceWhenAnAskedRoleCannotFinish(TurnEnd end, string reason)
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Second, Third);
        Ask(w, thread, $"{First},{Second},{Third}", 1);

        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, _) =>
        {
            if (turn.Role.Name == Second)
            {
                return new TurnResult(end, "session-2", Detail: "Workspace not trusted.");
            }

            backend!.Post(turn, "lead", "message", "Answer of " + turn.Role.Name);
            return null;
        });
        var outcome = Run(w, thread, backend);

        Assert.Equal([First, Second], Woken(backend));
        Assert.Equal(reason, Reason(outcome));
        Assert.Equal(end == TurnEnd.Failed ? ExitCodes.Error : ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("Answer of " + First, outcome.Message);

        if (end == TurnEnd.Failed)
        {
            var next = Play(w, (b, turn) => b.Post(turn, "lead", "message", "Answer of " + turn.Role.Name));
            Run(w, thread, next);
            Assert.Equal([Second, Third], Woken(next));
        }
    }

    [Fact]
    [Trait("AC", "meeting.collect-interrupted")]
    public void Run_StopsAtTheCostLimitBeforeTheNextAskedRole()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread(First, Second, Third);
        Ask(w, thread, $"{First},{Second},{Third}", 1);

        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, _) =>
        {
            backend!.Post(turn, "lead", "message", "Answer of " + turn.Role.Name);
            return new TurnResult(TurnEnd.Done, "session-1", 0.60m);
        });
        var outcome = Run(w, thread, backend, Options with { MaxCost = 0.50m });

        Assert.Equal([First], Woken(backend));
        Assert.Equal(StopReasons.CostLimit, Reason(outcome));
        Assert.Contains("Answer of " + First, outcome.Message);
    }

    private static void Ask(MeetingWorkshop w, string thread, string to, int minute) =>
        Assert.Equal(ExitCodes.Ok, w.Post(MeetingWorkshop.Lead, thread, to, "question", "What is missing?", MeetingWorkshop.Now.AddMinutes(minute)).ExitCode);

    private static ScriptedBackend Play(MeetingWorkshop w, Action<ScriptedBackend, RoleTurn> turn)
    {
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (t, _) =>
        {
            turn(backend!, t);
            return null;
        });
        return backend;
    }

    private static Outcome Run(MeetingWorkshop w, string thread, ScriptedBackend backend, MeetOptions? options = null) =>
        MeetRunner.Run(w.Worktree, thread, backend, options ?? Options, MeetingWorkshop.Lead);

    private static IEnumerable<string> Woken(ScriptedBackend backend) => backend.Turns.Select(t => t.Role.Name);

    private static string Reason(Outcome outcome) => MeetingWorkshop.DataOf(outcome)["stopReason"]!.GetValue<string>();
}
