using System.Text.Json.Nodes;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

/// <summary>A backend that plays each role from a script instead of starting Claude Code.</summary>
public sealed class ScriptedBackend(MeetingWorkshop workshop, Func<RoleTurn, int, TurnResult?> script) : IRoleBackend
{
    public List<RoleTurn> Turns { get; } = [];

    private DateTimeOffset _clock = MeetingWorkshop.Now.AddHours(1);

    public TurnResult RunTurn(RoleTurn turn)
    {
        Turns.Add(turn);
        return script(turn, Turns.Count) ?? new TurnResult(TurnEnd.Done, "session-" + turn.Role.Name);
    }

    /// <summary>Posts as the woken role, a minute after the previous post.</summary>
    public Outcome Post(RoleTurn turn, string to, string kind, string body, string? replyTo = null, string? refs = null)
    {
        _clock = _clock.AddMinutes(1);
        return workshop.Post(MeetingWorkshop.AsRole(turn.Role.Name), turn.ThreadId, to, kind, body, _clock, replyTo, refs);
    }
}

public class MeetRunTests
{
    private static readonly MeetOptions Options = new(TimeSpan.FromMinutes(30), null);

    private static string Reason(Outcome outcome) => MeetingWorkshop.DataOf(outcome)["stopReason"]!.GetValue<string>();

    private static (MeetingWorkshop W, string Thread) Thread(params string[] roles)
    {
        var w = new MeetingWorkshop();
        var thread = w.OpenThread(roles);
        w.Post(MeetingWorkshop.Lead, thread, roles[0], "message", "Please start.", MeetingWorkshop.Now.AddMinutes(1));
        return (w, thread);
    }

    [Fact]
    [Trait("AC", "meeting.run-order")]
    public void Run_WakesOneRoleAtATimeInMessageOrder()
    {
        var (w, thread) = Thread("ui-ux", "implementer");
        using var _ = w;
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, n) =>
        {
            if (turn.Role.Name == "ui-ux")
            {
                backend!.Post(turn, "implementer", "proposal", "Mockup v1", refs: "mockups/v1.html");
            }
            else
            {
                backend!.Post(turn, "lead", "message", "Looks buildable.");
            }

            return null;
        });

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options, MeetingWorkshop.Lead);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Equal(["ui-ux", "implementer"], backend.Turns.Select(t => t.Role.Name));
        Assert.All(backend.Turns, t => Assert.Equal(MeetRunner.WakeSentence(thread), t.Prompt));
        Assert.Equal($"New messages for you in thread {thread}: run sforge thread read {thread} --new, " +
            $"then answer with sforge thread post {thread} --to <participant> --body <text> (options: sforge help thread)", MeetRunner.WakeSentence(thread));
        var data = MeetingWorkshop.DataOf(outcome);
        Assert.Equal(["ui-ux", "implementer"], data["deliveries"]!.AsArray().Select(d => d!["role"]!.GetValue<string>()));
        Assert.Equal(["Mockup v1", "Looks buildable."], data["messages"]!.AsArray().Select(m => m!["body"]!.GetValue<string>()));
        Assert.Contains("ui-ux", outcome.Message);
        Assert.Contains("Looks buildable.", outcome.Message);
    }

    [Theory]
    [Trait("AC", "meeting.run-stop-points")]
    [InlineData("lead", "message", "lead")]
    [InlineData("developer", "message", "developer")]
    [InlineData("developer", "decision-request", "decision-request")]
    public void Run_StopsForTheLeadTheDeveloperAndDecisions(string to, string kind, string reason)
    {
        var (w, thread) = Thread("ui-ux", "implementer");
        using var _ = w;
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, n) =>
        {
            backend!.Post(turn, to, kind, "Over to you.");
            return null;
        });

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options, MeetingWorkshop.Lead);

        Assert.Equal(reason, Reason(outcome));
        Assert.Single(backend.Turns);
        if (kind == "decision-request")
        {
            var id = MeetingWorkshop.DataOf(outcome)["messages"]!.AsArray().Single()!["id"]!.GetValue<string>();
            Assert.Equal(id, MeetingWorkshop.DataOf(outcome)["decisionRequest"]!.GetValue<string>());
        }
    }

    [Fact]
    [Trait("AC", "meeting.run-stop-points")]
    public void Run_StopsWhenNothingIsLeftToDeliver()
    {
        var (w, thread) = Thread("ui-ux");
        using var _ = w;
        var backend = new ScriptedBackend(w, (turn, _) =>
        {
            ThreadCommands.Read(w.Worktree, turn.ThreadId, true, MeetingWorkshop.AsRole(turn.Role.Name));
            return null;
        });

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options, MeetingWorkshop.Lead);

        Assert.Equal(StopReasons.Idle, Reason(outcome));
        Assert.Single(backend.Turns);
    }

    [Fact]
    [Trait("AC", "meeting.run-stop-points")]
    public void Run_StopsAfterSixMessagesWithoutProgress()
    {
        var (w, thread) = Thread("ui-ux", "implementer");
        using var _ = w;
        string? questionId = null;
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, n) =>
        {
            var other = turn.Role.Name == "ui-ux" ? "implementer" : "ui-ux";
            switch (n)
            {
                case 1:
                    questionId = MeetingWorkshop.DataOf(backend!.Post(turn, other, "question", "Q?"))["message"]!["id"]!.GetValue<string>();
                    break;
                case 3:
                    backend!.Post(turn, other, "message", "See this.", refs: "r1");
                    break;
                case 5:
                    backend!.Post(turn, other, "message", "Answering Q.", replyTo: questionId);
                    break;
                default:
                    backend!.Post(turn, other, "message", "Hmm " + n);
                    break;
            }

            return null;
        });

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options, MeetingWorkshop.Lead);

        Assert.Equal(StopReasons.NoProgress, Reason(outcome));
        Assert.Equal(11, backend.Turns.Count);
    }

    [Fact]
    [Trait("AC", "meeting.run-stop-points")]
    public void Run_StopsAtSixtyMessages()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread("ui-ux", "implementer");
        for (var i = 0; i < 58; i++)
        {
            w.Post(MeetingWorkshop.Lead, thread, "developer", "message", "note " + i, MeetingWorkshop.Now.AddSeconds(i));
        }

        w.Post(MeetingWorkshop.Lead, thread, "ui-ux", "message", "Please start.", MeetingWorkshop.Now.AddMinutes(5));
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, n) =>
        {
            backend!.Post(turn, "implementer", "proposal", "v" + n, refs: "v" + n);
            return null;
        });

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options, MeetingWorkshop.Lead);

        Assert.Equal(StopReasons.MessageLimit, Reason(outcome));
        Assert.Equal(["ui-ux"], backend.Turns.Select(t => t.Role.Name));
    }

    [Theory]
    [Trait("AC", "meeting.run-stop-points")]
    [InlineData(TurnEnd.Blocked, "blocked")]
    [InlineData(TurnEnd.Timeout, "timeout")]
    public void Run_StopsWhenARoleIsBlockedOrTooSlow(TurnEnd end, string reason)
    {
        var (w, thread) = Thread("ui-ux");
        using var _ = w;
        var backend = new ScriptedBackend(w, (_, _) => new TurnResult(end, "session-42"));

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options with { TurnTimeout = TimeSpan.FromMinutes(7) }, MeetingWorkshop.Lead);

        Assert.Equal(reason, Reason(outcome));
        Assert.Equal(TimeSpan.FromMinutes(7), Assert.Single(backend.Turns).Timeout);
        if (end == TurnEnd.Blocked)
        {
            Assert.Contains("ui-ux", outcome.Message);
            Assert.Contains("session-42", outcome.Message);
        }
    }

    [Fact]
    [Trait("AC", "meeting.run-stop-points")]
    public void Run_RefusesAClosedThread()
    {
        var (w, thread) = Thread("ui-ux");
        using var _ = w;
        ThreadCommands.Close(w.Worktree, thread, "Done", MeetingWorkshop.Lead, MeetingWorkshop.Now.AddMinutes(2));
        var backend = new ScriptedBackend(w, (_, _) => null);

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options, MeetingWorkshop.Lead);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Empty(backend.Turns);
    }

    /// <summary>Records every process and plays the role's hooks by writing its session file.</summary>
    private sealed class RecordingRunner(string worktree, Func<DateTimeOffset> clock) : IProcessRunner
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Func<ProcessSpec, ProcessResult>? Reply { get; set; }

        public ProcessResult Run(ProcessSpec spec, TimeSpan timeout)
        {
            Specs.Add(spec);
            if (Reply is not null)
            {
                return Reply(spec);
            }

            if (spec.Arguments.Contains("--bg"))
            {
                var role = RoleOf(spec);
                var id = spec.Arguments.Contains("--resume")
                    ? spec.Arguments[spec.Arguments.ToList().IndexOf("--resume") + 1]
                    : "a1b2c3d4-0000-4000-8000-" + role.GetHashCode().ToString("x8").PadLeft(12, '0');
                var file = Path.Combine(worktree, ".sforge", "sessions", id + ".json");
                var stops = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file))!["stops"]!.GetValue<int>() : 0;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, new JsonObject
                {
                    ["version"] = 1,
                    ["sessionId"] = id,
                    ["role"] = role,
                    ["state"] = "idle",
                    ["updatedAt"] = clock().AddSeconds(1),
                    ["stops"] = stops + 1,
                }.ToJsonString());
            }

            return new ProcessResult(0, []);
        }

        /// <summary>The role a background session gets: from its settings file, as Claude Code applies it.</summary>
        private string RoleOf(ProcessSpec spec)
        {
            var args = spec.Arguments.ToList();
            if (args.Contains("--resume"))
            {
                var id = args[args.IndexOf("--resume") + 1];
                var saved = Path.Combine(worktree, ".sforge", "sessions", id + ".json");
                return JsonNode.Parse(File.ReadAllText(saved))!["role"]!.GetValue<string>();
            }

            return args.Contains("--settings")
                ? JsonNode.Parse(File.ReadAllText(args[args.IndexOf("--settings") + 1]))!["env"]?["SFORGE_ROLE"]?.GetValue<string>() ?? "lead"
                : "lead";
        }
    }

    private static RoleTurn Turn(MeetingWorkshop w, string thread, RoleDefinition role) =>
        new(role, w.Id, w.Worktree, thread, MeetRunner.WakeSentence(thread), TimeSpan.FromMinutes(5));

    [Fact]
    [Trait("AC", "meeting.run-backend-background")]
    public void Background_StartsEachRoleAsANamedBackgroundSessionThenResumesIt()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread("ui-ux");
        var now = MeetingWorkshop.Now;
        var runner = new RecordingRunner(w.Worktree, () => now);
        var backend = new BackgroundBackend(runner, () => now, span => now += span, null);
        var uiux = new RoleDefinition("ui-ux", "sforge:ui-ux", RoleAccess.Scratch, "sonnet", ["spec"]);

        var first = backend.RunTurn(Turn(w, thread, uiux));

        Assert.Equal(TurnEnd.Done, first.End);
        Assert.Null(first.Cost);
        var start = Assert.Single(runner.Specs);
        Assert.Equal("claude", start.File);
        var args = start.Arguments.ToList();
        Assert.Contains("--bg", args);
        Assert.Equal($"{w.Id}-ui-ux", args[args.IndexOf("--name") + 1]);
        Assert.Equal("sforge:ui-ux", args[args.IndexOf("--agent") + 1]);
        Assert.Equal("sonnet", args[args.IndexOf("--model") + 1]);
        Assert.DoesNotContain("--disallowedTools", args);
        Assert.Equal(MeetRunner.WakeSentence(thread), args[^1]);
        Assert.False(start.Environment.ContainsKey("SFORGE_ROLE"));
        var settings = args[args.IndexOf("--settings") + 1];
        Assert.Equal(Path.Combine(w.Worktree, ".sforge", "roles", "ui-ux.settings.json"), settings);
        Assert.Equal("ui-ux", JsonNode.Parse(File.ReadAllText(settings))!["env"]!["SFORGE_ROLE"]!.GetValue<string>());
        Assert.Equal(w.Worktree, start.WorkingDirectory);
        Assert.False(string.IsNullOrEmpty(first.SessionId));

        runner.Specs.Clear();
        var second = backend.RunTurn(Turn(w, thread, uiux));

        Assert.Equal(TurnEnd.Done, second.End);
        Assert.Equal(first.SessionId, second.SessionId);
        Assert.Equal(2, runner.Specs.Count);
        Assert.Equal("stop", runner.Specs[0].Arguments[0]);
        Assert.StartsWith(runner.Specs[0].Arguments[1], first.SessionId!);
        Assert.Equal(["--bg", "--resume", first.SessionId!, MeetRunner.WakeSentence(thread)], runner.Specs[1].Arguments);
    }

    [Fact]
    [Trait("AC", "meeting.run-backend-background")]
    public void Background_StartsAReadOnlyRoleWithoutEditTools()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread("ui-ux");
        var now = MeetingWorkshop.Now;
        var runner = new RecordingRunner(w.Worktree, () => now);
        var backend = new BackgroundBackend(runner, () => now, span => now += span, null);
        var verifier = new RoleDefinition("verifier", "sforge:verifier", RoleAccess.Read, null, ["verify"]);

        backend.RunTurn(Turn(w, thread, verifier));

        var args = Assert.Single(runner.Specs).Arguments.ToList();
        Assert.Equal("Edit,Write,MultiEdit,NotebookEdit", args[args.IndexOf("--disallowedTools") + 1]);
        Assert.DoesNotContain("--model", args);
    }

    private static ProcessResult Result(string sessionId, decimal totalCost) =>
        new(0,
        [
            """{"type":"system","subtype":"init"}""",
            new JsonObject { ["type"] = "result", ["subtype"] = "success", ["total_cost_usd"] = totalCost, ["session_id"] = sessionId }.ToJsonString(),
        ]);

    [Fact]
    [Trait("AC", "meeting.run-backend-headless")]
    public void Headless_RunsOneProcessPerTurnAndCountsTheTurnCost()
    {
        using var w = new MeetingWorkshop();
        var thread = w.OpenThread("ui-ux");
        var runner = new RecordingRunner(w.Worktree, () => MeetingWorkshop.Now);
        var totals = new Queue<decimal>([0.05m, 0.12m]);
        runner.Reply = spec =>
        {
            var args = spec.Arguments.ToList();
            var id = args.Contains("--session-id") ? args[args.IndexOf("--session-id") + 1] : args[args.IndexOf("--resume") + 1];
            return Result(id, totals.Dequeue());
        };
        var sforge = @"C:\tools\sforge.exe";
        var backend = new HeadlessBackend(runner, sforge, null);
        var verifier = new RoleDefinition("verifier", "sforge:verifier", RoleAccess.Read, "haiku", ["verify"]);

        var first = backend.RunTurn(Turn(w, thread, verifier));
        var second = backend.RunTurn(Turn(w, thread, verifier));

        var a = runner.Specs[0].Arguments.ToList();
        Assert.Equal("claude", runner.Specs[0].File);
        Assert.Contains("-p", a);
        Assert.True(Guid.TryParse(a[a.IndexOf("--session-id") + 1], out _));
        Assert.Equal("sforge:verifier", a[a.IndexOf("--agent") + 1]);
        Assert.Equal("stream-json", a[a.IndexOf("--output-format") + 1]);
        Assert.Contains("--verbose", a);
        Assert.Contains($"Bash({sforge} thread *)", a[a.IndexOf("--allowedTools") + 1]);
        Assert.Equal("haiku", a[a.IndexOf("--model") + 1]);
        Assert.Equal("Edit,Write,MultiEdit,NotebookEdit", a[a.IndexOf("--disallowedTools") + 1]);
        Assert.Equal(MeetRunner.WakeSentence(thread), a[^1]);
        Assert.Equal("verifier", runner.Specs[0].Environment["SFORGE_ROLE"]);

        var b = runner.Specs[1].Arguments.ToList();
        Assert.DoesNotContain("--session-id", b);
        Assert.Equal(a[a.IndexOf("--session-id") + 1], b[b.IndexOf("--resume") + 1]);
        Assert.Equal(0.05m, first.Cost);
        Assert.Equal(0.07m, second.Cost);
        Assert.Equal(first.SessionId, second.SessionId);
    }

    [Fact]
    [Trait("AC", "meeting.run-backend-headless")]
    public void Run_StopsAtTheCostLimitAndKeepsTheCostPerRole()
    {
        var (w, thread) = Thread("ui-ux", "implementer");
        using var _ = w;
        ScriptedBackend? backend = null;
        backend = new ScriptedBackend(w, (turn, n) =>
        {
            backend!.Post(turn, turn.Role.Name == "ui-ux" ? "implementer" : "ui-ux", "proposal", "v" + n, refs: "v" + n);
            return new TurnResult(TurnEnd.Done, "s-" + turn.Role.Name, 0.30m);
        });

        var outcome = MeetRunner.Run(w.Worktree, thread, backend, Options with { MaxCost = 0.50m }, MeetingWorkshop.Lead);

        Assert.Equal(StopReasons.CostLimit, Reason(outcome));
        Assert.Equal(2, backend.Turns.Count);
        var costs = w.ThreadJson(thread)["costs"]!;
        Assert.Equal(0.30m, costs["ui-ux"]!.GetValue<decimal>());
        Assert.Equal(0.30m, costs["implementer"]!.GetValue<decimal>());
    }
}
