using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sforge.Core.Hooks;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>sforge list</c> checks the states in the session files with <c>claude agents --json</c>. The files are written by
/// the hooks; claude and its config folder are fakes.
/// </summary>
public sealed class LiveSessionStateTests : IDisposable
{
    private static readonly DateTimeOffset T0 = MeetingWorkshop.Now;

    private readonly MeetingWorkshop _w = new();

    private readonly string _home = Directory.CreateTempSubdirectory("sforge-live-").FullName;

    private readonly FakeClaude _claude = new();

    public void Dispose()
    {
        _w.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    /// <summary>Stands for the claude executable: gives one answer and keeps what it was asked.</summary>
    private sealed class FakeClaude : IProcessRunner
    {
        public ProcessResult Answer { get; set; } = new(0, ["[]"]);

        public List<(ProcessSpec Spec, TimeSpan Timeout)> Calls { get; } = [];

        public ProcessResult Run(ProcessSpec spec, TimeSpan timeout)
        {
            Calls.Add((spec, timeout));
            return Answer;
        }

        /// <summary>Answers as claude 2.1.339 prints it: one JSON array over several lines.</summary>
        public void Lists(params (string Id, string Status)[] sessions)
        {
            var list = new JsonArray(sessions.Select(s => (JsonNode)new JsonObject
            {
                ["pid"] = 4711,
                ["cwd"] = "C:\\somewhere\\else",
                ["kind"] = "interactive",
                ["startedAt"] = 1796997108713,
                ["sessionId"] = s.Id,
                ["name"] = "測試",
                ["status"] = s.Status,
            }).ToArray());
            Answer = new ProcessResult(0, list.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Split('\n'));
        }
    }

    private void FileSays(string sessionId, AgentState state, string? worktree = null) =>
        ClaudeHooks.RecordState(
            new JsonObject { ["session_id"] = sessionId, ["cwd"] = worktree ?? _w.Worktree }.ToJsonString(), state, MeetingWorkshop.Lead, T0);

    /// <summary>The default config folder holds the conversation of these sessions.</summary>
    private void HasTranscripts(params string[] sessionIds)
    {
        var project = Directory.CreateDirectory(Path.Combine(_home, ".claude", "projects", "C--some-project")).FullName;
        foreach (var id in sessionIds)
        {
            File.WriteAllText(Path.Combine(project, id + ".jsonl"), "{}\n");
        }
    }

    private Outcome List(string? configFolder = null)
    {
        var outcome = TaskService.List(_w.Repo.Root, new ClaudeSessions(_claude, configFolder, _home));
        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        return outcome;
    }

    private static JsonObject Workshop(Outcome outcome) =>
        Assert.Single(MeetingWorkshop.DataOf(outcome)["workshops"]!.AsArray())!.AsObject();

    private static string StateOf(JsonObject workshop) => workshop["state"]!.GetValue<string>();

    private static Dictionary<string, string> SessionStatesOf(JsonObject workshop) =>
        workshop["sessions"]!.AsArray().ToDictionary(s => s!["id"]!.GetValue<string>(), s => s!["state"]!.GetValue<string>());

    [Fact]
    [Trait("AC", "live-state.gone")]
    public void List_ShowsASessionThatClaudeNoLongerListsAsIdle()
    {
        FileSays("killed-running", AgentState.Running);
        FileSays("killed-waiting", AgentState.Waiting);
        FileSays("alive", AgentState.Running);
        HasTranscripts("killed-running", "killed-waiting", "alive");
        _claude.Lists(("alive", "busy"));

        var outcome = List();

        var sessions = SessionStatesOf(Workshop(outcome));
        Assert.Equal("idle", sessions["killed-running"]);
        Assert.Equal("idle", sessions["killed-waiting"]);
        Assert.Equal("running", sessions["alive"]);
        Assert.Equal("running", StateOf(Workshop(outcome)));
        Assert.Contains(" running ", outcome.Message);
        Assert.DoesNotContain("waiting", outcome.Message);
    }

    [Fact]
    [Trait("AC", "live-state.gone")]
    public void List_ShowsTheOnlyKilledSessionAsIdle()
    {
        FileSays("killed", AgentState.Running);
        HasTranscripts("killed");
        _claude.Lists();

        var outcome = List();

        Assert.Equal("idle", StateOf(Workshop(outcome)));
        Assert.Contains(" idle ", outcome.Message);
    }

    [Fact]
    [Trait("AC", "live-state.idle")]
    public void List_ShowsAnInterruptedSessionAsIdleWhereverClaudeSaysItIs()
    {
        FileSays("interrupted", AgentState.Running);
        FileSays("answered", AgentState.Waiting);
        _claude.Lists(("interrupted", "idle"), ("answered", "idle"));

        var workshop = Workshop(List());

        Assert.All(SessionStatesOf(workshop).Values, state => Assert.Equal("idle", state));
        Assert.Equal("idle", StateOf(workshop));
    }

    [Fact]
    [Trait("AC", "live-state.question")]
    public void List_ShowsWhetherAnActiveSessionWaitsForTheDeveloper()
    {
        FileSays("allowed", AgentState.Waiting);
        FileSays("asks", AgentState.Running);
        FileSays("unknown-status", AgentState.Running);
        _claude.Lists(("allowed", "busy"), ("asks", "waiting"), ("unknown-status", "something-new"));

        var sessions = SessionStatesOf(Workshop(List()));

        Assert.Equal("running", sessions["allowed"]);
        Assert.Equal("waiting", sessions["asks"]);
        Assert.Equal("running", sessions["unknown-status"]);
    }

    public static TheoryData<int, string, bool> UnusableAnswers => new()
    {
        { -1, "Cannot start claude: The system cannot find the file specified.", false },
        { 1, "stderr: error: unknown option '--json'", false },
        { -1, "[]", true },
        { 1, "[]", false },
        { 0, "No sessions.", false },
        { 0, "{ \"sessions\": [] }", false },
        { 0, "", false },
    };

    [Theory]
    [MemberData(nameof(UnusableAnswers))]
    [Trait("AC", "live-state.no-answer")]
    public void List_KeepsTheStateOfTheFileWithoutAUsableAnswer(int exitCode, string output, bool timedOut)
    {
        FileSays("session", AgentState.Running);
        HasTranscripts("session");
        _claude.Answer = new ProcessResult(exitCode, [output], timedOut);

        Assert.Equal("running", StateOf(Workshop(List())));
    }

    [Fact]
    [Trait("AC", "live-state.other-config")]
    public void List_KeepsTheStateOfASessionThatTheConfigFolderDoesNotKnow()
    {
        FileSays("elsewhere", AgentState.Running);
        HasTranscripts("another");
        _claude.Lists();

        Assert.Equal("running", StateOf(Workshop(List())));
    }

    [Fact]
    [Trait("AC", "live-state.ask-once")]
    public void List_DoesNotStartClaudeWhenAllSessionsAreIdle()
    {
        FileSays("ended", AgentState.Running);
        FileSays("active", AgentState.Running);
        _claude.Lists(("ended", "idle"), ("active", "busy"));
        List();
        Assert.Single(_claude.Calls);

        FileSays("ended", AgentState.Idle);
        FileSays("active", AgentState.Idle);
        List();

        Assert.Single(_claude.Calls);
    }

    [Fact]
    [Trait("AC", "live-state.ask-once")]
    public void List_AsksClaudeOnceForAllWorkshops()
    {
        TaskService.Start(new StartOptions(_w.Repo.Root, "feat", "second", "Second task", null, T0));
        var second = Path.Combine(_w.Repo.Root, ".claude", "worktrees", "20261208-second");
        FileSays("first-session", AgentState.Running);
        FileSays("second-session", AgentState.Running, second);
        _claude.Lists(("first-session", "idle"), ("second-session", "idle"));
        var config = Path.Combine(_home, "other-config");

        var workshops = MeetingWorkshop.DataOf(List(config))["workshops"]!.AsArray();

        Assert.Equal(["idle", "idle"], workshops.Select(w => w!["state"]!.GetValue<string>()));
        var (spec, timeout) = Assert.Single(_claude.Calls);
        Assert.Equal("claude", spec.File);
        Assert.Equal(["agents", "--json"], spec.Arguments);
        Assert.Equal(config, spec.Environment["CLAUDE_CONFIG_DIR"]);
        Assert.Equal(TimeSpan.FromSeconds(3), timeout);
    }

    [Fact]
    [Trait("AC", "live-state.ask-once")]
    public void List_LooksForTheTranscriptInTheConfigFolderOfSforge()
    {
        FileSays("killed", AgentState.Running);
        HasTranscripts("killed");
        _claude.Lists();

        Assert.Equal("running", StateOf(Workshop(List(Path.Combine(_home, "other-config")))));
        Assert.Equal("idle", StateOf(Workshop(List(Path.Combine(_home, ".claude")))));
    }

    [Fact]
    [Trait("AC", "live-state.old-fields")]
    public void List_KeepsTheFieldsTheTimesAndTheFileOfACorrectedSession()
    {
        FileSays("interrupted", AgentState.Running);
        var file = Path.Combine(_w.Worktree, ".sforge", "sessions", "interrupted.json");
        var before = File.ReadAllText(file);
        _claude.Lists(("interrupted", "idle"));

        var workshop = Workshop(List());

        Assert.Equal(
            ["id", "title", "type", "phase", "branch", "path", "state", "stateUpdatedAt", "sessions", "progress"],
            workshop.Select(f => f.Key));
        Assert.Equal("idle", StateOf(workshop));
        Assert.Equal(T0, workshop["stateUpdatedAt"]!.GetValue<DateTimeOffset>());
        var session = Assert.Single(workshop["sessions"]!.AsArray())!.AsObject();
        Assert.Equal(["id", "role", "state", "updatedAt"], session.Select(f => f.Key));
        Assert.Equal(T0, session["updatedAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact]
    [Trait("AC", "live-state.unreadable-file")]
    public void List_LeavesOutASessionFileWithoutReadPermission()
    {
        FileSays("readable", AgentState.Idle);
        FileSays("denied", AgentState.Idle);
        var file = new FileInfo(Path.Combine(_w.Worktree, ".sforge", "sessions", "denied.json"));
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny);
        var security = file.GetAccessControl();
        security.AddAccessRule(deny);
        file.SetAccessControl(security);

        try
        {
            Assert.Equal(["readable"], SessionStatesOf(Workshop(List())).Keys);
        }
        finally
        {
            security.RemoveAccessRule(deny);
            file.SetAccessControl(security);
        }
    }

    /// <summary>One conversation resumed in two terminals: claude lists its id twice.</summary>
    [Theory]
    [InlineData("idle", "busy", "running")]
    [InlineData("busy", "waiting", "waiting")]
    [InlineData("idle", "idle", "idle")]
    public void List_TakesTheMostUrgentStatusOfASessionListedTwice(string first, string second, string expected)
    {
        FileSays("resumed", AgentState.Running);
        _claude.Lists(("resumed", first), ("resumed", second));

        Assert.Equal(expected, StateOf(Workshop(List())));
    }

    [Fact]
    public void List_ReadsTheAnswerBesideAnErrorLine()
    {
        FileSays("interrupted", AgentState.Running);
        _claude.Lists(("interrupted", "idle"));
        _claude.Answer = _claude.Answer with { Output = ["stderr: a warning", .. _claude.Answer.Output] };

        Assert.Equal("idle", StateOf(Workshop(List())));
    }
}
