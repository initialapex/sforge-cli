using System.Text.Json.Nodes;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

public class MeetRunPathTests
{
    private const string Sforge = @"C:\tools\sforge.exe";

    private static readonly MeetOptions Options = new(TimeSpan.FromMinutes(30), null, Sforge);

    private static string Reason(Outcome outcome) => MeetingWorkshop.DataOf(outcome)["stopReason"]!.GetValue<string>();

    private static (MeetingWorkshop W, string Thread) Asked(string role)
    {
        var w = new MeetingWorkshop();
        var thread = w.OpenThread(role);
        w.Post(MeetingWorkshop.Lead, thread, role, "question", "Blue or green?", MeetingWorkshop.Now.AddMinutes(1));
        return (w, thread);
    }

    /// <summary>What a role does with its wake sentence: runs the read command, as its session would.</summary>
    private static void ReadAs(MeetingWorkshop w, RoleTurn turn) =>
        Assert.Equal(ExitCodes.Ok, ThreadCommands.Read(w.Worktree, turn.ThreadId, true, MeetingWorkshop.AsRole(turn.Role.Name)).ExitCode);

    [Fact]
    [Trait("AC", "meeting.wake-sforge-path")]
    public void Run_WakesARoleWithTheAbsoluteSforgeCommandToReadAndPost()
    {
        var (w, thread) = Asked("ui-ux");
        using var _ = w;
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, _) =>
        {
            backend!.Post(turn, "lead", "answer", "Blue.");
            return null;
        });

        MeetRunner.Run(w.Worktree, thread, backend, Options, MeetingWorkshop.Lead);

        var prompt = Assert.Single(backend.Turns).Prompt;
        Assert.Contains($"run C:/tools/sforge.exe thread read {thread} --new", prompt);
        Assert.Contains($"C:/tools/sforge.exe thread post {thread}", prompt);
        Assert.DoesNotContain(@"C:\tools", prompt);
    }

    [Fact]
    [Trait("AC", "meeting.wake-sforge-path")]
    public void Run_QuotesAnSforgePathWithASpace()
    {
        var (w, thread) = Asked("ui-ux");
        using var _ = w;
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, _) =>
        {
            backend!.Post(turn, "lead", "answer", "Blue.");
            return null;
        });

        MeetRunner.Run(w.Worktree, thread, backend, Options with { Sforge = @"C:\Program Files\sforge\sforge.exe" }, MeetingWorkshop.Lead);

        var prompt = Assert.Single(backend.Turns).Prompt;
        Assert.Contains($"run \"C:/Program Files/sforge/sforge.exe\" thread read {thread} --new", prompt);
        Assert.Contains($"\"C:/Program Files/sforge/sforge.exe\" thread post {thread}", prompt);
    }

    private sealed class ResultRunner : IProcessRunner
    {
        public List<ProcessSpec> Specs { get; } = [];

        public ProcessResult Run(ProcessSpec spec, TimeSpan timeout)
        {
            Specs.Add(spec);
            var args = spec.Arguments.ToList();
            var id = args[args.IndexOf("--session-id") + 1];
            return new ProcessResult(0,
                [new JsonObject { ["type"] = "result", ["subtype"] = "success", ["total_cost_usd"] = 0.01m, ["session_id"] = id }.ToJsonString()]);
        }
    }

    [Fact]
    [Trait("AC", "meeting.wake-sforge-path")]
    public void Headless_AllowsTheSforgeCommandTheWakeSentenceNames()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread("verifier");
        var runner = new ResultRunner();
        var backend = new HeadlessBackend(runner, Sforge, null);
        var verifier = new RoleDefinition("verifier", "sforge:verifier", RoleAccess.Read, null, ["verify"]);

        backend.RunTurn(new RoleTurn(verifier, w.Id, w.Worktree, thread, MeetRunner.WakeSentence(thread, MeetRunner.CommandOf(Sforge)), TimeSpan.FromMinutes(5)));

        var args = Assert.Single(runner.Specs).Arguments.ToList();
        var allowed = args[args.IndexOf("--allowedTools") + 1].Split(',');
        Assert.Contains("Bash(C:/tools/sforge.exe thread *)", allowed);
        Assert.Contains(@"Bash(C:\tools\sforge.exe thread *)", allowed);
    }

    [Fact]
    [Trait("AC", "meeting.silent-turn")]
    public void Run_FailsATurnThatNeitherReadNorPosted()
    {
        var (w, thread) = Asked("ui-ux");
        using var _ = w;
        var silent = new ScriptedBackend(w, (_, _) => new TurnResult(TurnEnd.Done, "session-77"));

        var first = MeetRunner.Run(w.Worktree, thread, silent, Options, MeetingWorkshop.Lead);

        Assert.Equal(StopReasons.Failed, Reason(first));
        Assert.Equal(ExitCodes.Error, first.ExitCode);
        Assert.Contains("ui-ux", first.Message);
        Assert.Contains("session-77", first.Message);
        Assert.DoesNotContain("every role has answered", first.Message);
        Assert.Equal("failed", MeetingWorkshop.DataOf(first)["deliveries"]!.AsArray().Single()!["end"]!.GetValue<string>());

        ScriptedBackend? working = null;
        working = new ScriptedBackend(w, (turn, _) =>
        {
            ReadAs(w, turn);
            working!.Post(turn, "lead", "answer", "Blue.");
            return null;
        });
        var second = MeetRunner.Run(w.Worktree, thread, working, Options, MeetingWorkshop.Lead);

        Assert.Equal(["ui-ux"], working.Turns.Select(t => t.Role.Name));
        Assert.Equal(StopReasons.Lead, Reason(second));
    }

    [Fact]
    [Trait("AC", "meeting.read-without-answer")]
    public void Run_NamesARoleThatReadButPostedNothing()
    {
        var (w, thread) = Asked("ui-ux");
        using var _ = w;
        var quiet = new ScriptedBackend(w, (turn, _) =>
        {
            ReadAs(w, turn);
            return null;
        });

        var outcome = MeetRunner.Run(w.Worktree, thread, quiet, Options, MeetingWorkshop.Lead);

        Assert.Equal(StopReasons.Idle, Reason(outcome));
        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("ui-ux read its messages but posted nothing", outcome.Message);
        Assert.DoesNotContain("every role has answered", outcome.Message);
        Assert.Single(quiet.Turns);
    }
}
