using Sforge.Cli;
using Sforge.Core.Git;
using Sforge.Core.Lessons;
using Sforge.Core.Locking;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>The local lessons store, the events the CLI records, and the sforge export (T6).</summary>
public sealed class LessonsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
    private readonly TempRepo _repo = new();
    private readonly string _root;
    private readonly string _worktree;
    private readonly GitRunner _git;

    public LessonsTests()
    {
        _root = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "lessons");
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "calc", null, null, Now));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-calc");
        _git = new GitRunner(_worktree);
        var req = new Workshop(_worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req).Replace("## Acceptance\n\n",
            "## Acceptance\n\n### calc.add\n- level: auto\n- steps:\n  1. Add(2, 3) -> 5\n\n"));
    }

    public void Dispose() => _repo.Dispose();

    private static LessonInput Input(string? kind = "skipped-verifier", string? scope = "sforge",
        string? what = "Verified in the main session", string? where = null, string? fix = "forge verify phase") =>
        new(kind, scope, what, where, fix);

    private IReadOnlyList<Lesson> Stored(string? root = null)
    {
        var file = LessonStore.FileFor(root ?? _root, _repo.Root);
        return File.Exists(file) ? LessonStore.Load(file) : [];
    }

    private IReadOnlyList<Lesson> StoredByTheCli() => Stored(LessonsEnvironment.Root);

    [Fact]
    [Trait("AC", "lessons.add-records")]
    public void Add_RecordsAnEventWithTheTask()
    {
        var outcome = LessonCommands.Add(_worktree, _root, Input(), Now);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var lesson = Assert.Single(Stored());
        Assert.False(string.IsNullOrEmpty(lesson.Id));
        Assert.Equal(Now, lesson.Time);
        Assert.Equal("20261206-calc", lesson.Task);
        Assert.Equal("developer", lesson.Source);
        Assert.Equal("skipped-verifier", lesson.Kind);
        Assert.Equal("sforge", lesson.Scope);
        Assert.Equal("Verified in the main session", lesson.What);
        Assert.Equal("forge verify phase", lesson.Fix);
    }

    [Fact]
    [Trait("AC", "lessons.add-records")]
    public void Add_InTheMainCheckout_HasNoTask()
    {
        Assert.Equal(ExitCodes.Ok, LessonCommands.Add(_repo.Root, _root, Input(), Now).ExitCode);

        Assert.Null(Assert.Single(Stored()).Task);
    }

    [Fact]
    [Trait("AC", "lessons.add-records")]
    public void Add_RefusesAKindThatIsNotASlug()
    {
        var outcome = LessonCommands.Add(_worktree, _root, Input(kind: "Skipped Verifier"), Now);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("skipped-verifier", outcome.Message);
        Assert.Empty(Stored());
    }

    [Theory]
    [Trait("AC", "lessons.add-records")]
    [InlineData(null, "what")]
    [InlineData("sforge", null)]
    public void Add_NeedsScopeAndWhat(string? scope, string? what)
    {
        var outcome = LessonCommands.Add(_worktree, _root, Input(scope: scope, what: what), Now);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Usage", outcome.Message);
        Assert.Empty(Stored());
    }

    [Theory]
    [Trait("AC", "lessons.sforge-scope-generic")]
    [InlineData(@"Edited C:\work\x.cs before the target", null, null)]
    [InlineData("Ran the tests", "/home/a/x", null)]
    [InlineData("Ran the tests", null, "See https://host/x")]
    [InlineData("The widget-app build was skipped", null, null)]
    public void SforgeScope_RefusesProjectDetails(string what, string? where, string? fix)
    {
        using var widget = new NamedRepo("widget-app");

        var sforge = LessonCommands.Add(widget.Root, _root, Input(what: what, where: where, fix: fix), Now);

        Assert.Equal(ExitCodes.Error, sforge.ExitCode);
        Assert.Contains("without project details", sforge.Message);
        Assert.Empty(LessonStore.Load(LessonStore.FileFor(_root, widget.Root)));

        var project = LessonCommands.Add(widget.Root, _root, Input(scope: "project", what: what, where: where, fix: fix), Now);

        Assert.Equal(ExitCodes.Ok, project.ExitCode);
        Assert.Single(LessonStore.Load(LessonStore.FileFor(_root, widget.Root)));
    }

    [Fact]
    [Trait("AC", "lessons.list-groups")]
    public void List_GroupsByKindAndMarksRepeatedKinds()
    {
        WriteEvents(
            Event("a1", "t1", "skipped-verifier", "sforge", Now.AddDays(-2)),
            Event("a2", "t2", "skipped-verifier", "sforge", Now.AddDays(-1)),
            Event("b1", "t2", "verify-fail", "project", Now));

        var outcome = LessonCommands.List(_repo.Root, _root, null);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var groups = Assert.IsAssignableFrom<IReadOnlyList<LessonGroup>>(outcome.Data);
        var skipped = Assert.Single(groups, g => g.Kind == "skipped-verifier");
        Assert.Equal(2, skipped.Count);
        Assert.True(skipped.Repeated);
        Assert.Equal("sforge", skipped.Scope);
        Assert.Equal(Now.AddDays(-1), skipped.Last);
        Assert.Equal(["a1", "a2"], skipped.Ids);
        var failed = Assert.Single(groups, g => g.Kind == "verify-fail");
        Assert.Equal(1, failed.Count);
        Assert.False(failed.Repeated);
        Assert.Contains("skipped-verifier", outcome.Message);
        Assert.Contains("repeated", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lessons.list-groups")]
    public void List_FiltersByTask()
    {
        WriteEvents(
            Event("a1", "t1", "skipped-verifier", "sforge", Now.AddDays(-2)),
            Event("a2", "t2", "skipped-verifier", "sforge", Now.AddDays(-1)),
            Event("b1", "t2", "verify-fail", "project", Now));

        var groups = Assert.IsAssignableFrom<IReadOnlyList<LessonGroup>>(LessonCommands.List(_repo.Root, _root, "t1").Data);

        var only = Assert.Single(groups);
        Assert.Equal("skipped-verifier", only.Kind);
        Assert.Equal(["a1"], only.Ids);
    }

    [Fact]
    [Trait("AC", "lessons.list-groups")]
    public void List_WithoutEvents_SaysSo()
    {
        var outcome = LessonCommands.List(_repo.Root, _root, null);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("No lessons recorded", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lessons.verify-records-failure")]
    public void VerifyFailures_AreRecorded_AndPassesAreNot()
    {
        VerifyResults.Record(_worktree, "calc.add", "FAIL", null, null, "returns 0", Now);
        VerifyResults.Record(_worktree, "calc.add", "INCONCLUSIVE", null, null, null, Now);
        VerifyResults.Record(_worktree, "calc.add", "PASS", null, null, null, Now);

        var events = StoredByTheCli();
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal("verify", e.Source);
            Assert.Equal("project", e.Scope);
            Assert.Equal("calc.add", e.Where);
            Assert.Equal("20261206-calc", e.Task);
        });
        Assert.Equal("verify-fail", events[0].Kind);
        Assert.Equal("returns 0", events[0].What);
        Assert.Equal("verify-inconclusive", events[1].Kind);
        Assert.Equal("no note", events[1].What);
    }

    [Fact]
    [Trait("AC", "lessons.verify-records-failure")]
    public void VerifyRecord_Succeeds_WhenTheStoreCannotBeWritten()
    {
        var blocked = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "blocked");
        File.WriteAllText(blocked, "a file where the folder should be");

        var outcome = VerifyResults.Record(_worktree, "calc.add", "FAIL", null, null, "returns 0", Now, blocked);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
    }

    private const string CalcTest =
        """
        using Xunit;

        public class CalcTests
        {
            [Fact]
            [Trait("AC", "calc.add")]
            public void Add() => Assert.Equal(5, Calc.Add(2, 3));
        }
        """;

    private void LockCalcTests()
    {
        var test = Path.Combine(_worktree, "tests", "Calc.Tests", "CalcTests.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(test)!);
        File.WriteAllText(test, CalcTest);
        Assert.Equal(ExitCodes.Ok, TargetCommand.Run(_worktree, (_, _) => (1, "Failed: NotImplementedException")).ExitCode);
        File.WriteAllText(test, CalcTest.Replace("Calc.Add(2, 3)", "Calc.Add(3, 2)"));
        _git.Run("add", "-A");
    }

    private int CommitMsgHook(string message)
    {
        var file = Path.Combine(_worktree, ".sforge", "COMMIT_MSG");
        File.WriteAllText(file, message);
        return Program.Run(["hook", "git", "commit-msg", file], new StringReader(string.Empty), new StringWriter(), new StringWriter(), _worktree);
    }

    [Fact]
    [Trait("AC", "lessons.unlock-records")]
    public void AnAcceptedUnlock_IsRecordedOnce()
    {
        LockCalcTests();
        const string message = "test: swap the operands\n\nSforge-Unlock: CalcTests.Add; the spec changed\n";

        Assert.Equal(ExitCodes.Ok, CommitMsgHook(message));
        Assert.Equal(ExitCodes.Ok, CommitMsgHook(message));

        var lesson = Assert.Single(StoredByTheCli());
        Assert.Equal("unlock", lesson.Source);
        Assert.Equal("locked-test-changed", lesson.Kind);
        Assert.Equal("project", lesson.Scope);
        Assert.Equal("CalcTests.Add", lesson.Where);
        Assert.Equal("the spec changed", lesson.What);
    }

    [Fact]
    [Trait("AC", "lessons.one-event-per-unlock-commit")]
    public void OneCommitWithSeveralUnlocks_IsOneEvent()
    {
        LockCalcTests();
        const string message =
            "test: swap the operands\n\n"
            + "Sforge-Unlock: CalcTests.Add; the spec changed\n"
            + "Sforge-Unlock: CalcTests; the spec changed\n"
            + "Sforge-Unlock: tests/Calc.Tests/data.json; the data moved\n";

        Assert.Equal(ExitCodes.Ok, CommitMsgHook(message));
        Assert.Equal(ExitCodes.Ok, CommitMsgHook(message));

        var lesson = Assert.Single(StoredByTheCli());
        Assert.Equal("locked-test-changed", lesson.Kind);
        Assert.Equal("CalcTests.Add, CalcTests, tests/Calc.Tests/data.json", lesson.Where);
        Assert.Equal("the spec changed; the data moved", lesson.What);
        var group = Assert.Single((IReadOnlyList<LessonGroup>)LessonCommands.List(_worktree, LessonsEnvironment.Root, null).Data!);
        Assert.Equal(1, group.Count);
        Assert.False(group.Repeated);

        // A second agreement is a second event, and the kind is repeated.
        Assert.Equal(ExitCodes.Ok, CommitMsgHook("test: swap again\n\nSforge-Unlock: CalcTests.Add; the spec changed again\n"));
        group = Assert.Single((IReadOnlyList<LessonGroup>)LessonCommands.List(_worktree, LessonsEnvironment.Root, null).Data!);
        Assert.Equal(2, group.Count);
        Assert.True(group.Repeated);
    }

    [Fact]
    [Trait("AC", "lessons.unlock-records")]
    public void ARefusedCommit_RecordsNothing()
    {
        LockCalcTests();

        Assert.NotEqual(ExitCodes.Ok, CommitMsgHook("test: swap the operands\n"));

        Assert.Empty(StoredByTheCli());
    }

    [Fact]
    [Trait("AC", "lessons.export-sforge")]
    public void Export_WritesOnlyTheSforgeLessonsOfEveryRepository()
    {
        using var other = new NamedRepo("widget-app");
        WriteEvents(
            Event("a1", "t1", "skipped-verifier", "sforge", Now.AddDays(-2), what: "Verified in the main session", fix: "forge verify phase"),
            Event("b1", "t1", "verify-fail", "project", Now, what: "Calc.Add returns 0"));
        WriteEvents(other.Root,
            Event("c1", "t9", "skipped-verifier", "sforge", Now, what: "No verifier subagent was used"));
        var folder = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "usb");

        var outcome = LessonCommands.Export(_root, folder, false, Now);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var text = File.ReadAllText(Path.Combine(folder, "sforge-lessons-2026-12-06.md"));
        Assert.Contains("## skipped-verifier", text);
        Assert.Contains("events: 2", text);
        Assert.Contains("2026-12-04", text);
        Assert.Contains("Verified in the main session", text);
        Assert.Contains("No verifier subagent was used", text);
        Assert.Contains("forge verify phase", text);
        Assert.DoesNotContain("verify-fail", text);
        Assert.DoesNotContain("Calc.Add", text);
        Assert.DoesNotContain("widget-app", text);
        Assert.DoesNotContain(Path.GetDirectoryName(_repo.Root)!, text);
    }

    [Fact]
    [Trait("AC", "lessons.export-sforge")]
    public void Export_DryRunPrintsWithoutWriting()
    {
        WriteEvents(Event("a1", "t1", "skipped-verifier", "sforge", Now, what: "Verified in the main session"));
        var folder = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "usb");

        var outcome = LessonCommands.Export(_root, folder, true, Now);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("## skipped-verifier", outcome.Message);
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());
    }

    [Fact]
    [Trait("AC", "lessons.export-sforge")]
    public void Export_WithoutSforgeLessons_WritesNothing()
    {
        WriteEvents(Event("b1", "t1", "verify-fail", "project", Now));
        var folder = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "usb");

        var outcome = LessonCommands.Export(_root, folder, false, Now);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Contains("Nothing to export", outcome.Message);
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());
    }

    [Fact]
    [Trait("AC", "lessons.export-sforge")]
    public void Export_RefusesAnEventWithProjectDetails()
    {
        WriteEvents(Event("a1", "t1", "skipped-verifier", "sforge", Now, what: @"Edited D:\src\app\Main.cs"));
        var folder = Path.Combine(Path.GetDirectoryName(_repo.Root)!, "usb");

        var outcome = LessonCommands.Export(_root, folder, false, Now);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("a1", outcome.Message);
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());
    }

    [Fact]
    [Trait("AC", "lessons.session-rule")]
    public void TheSessionRules_SayToRecordCorrections()
    {
        var json = Hooks.SessionContext.Build(_repo.Root, @"C:\tools\sforge.exe")!;
        var text = System.Text.Json.Nodes.JsonNode.Parse(json)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();

        Assert.Contains("declines a confirmation", text);
        Assert.Contains("\"C:/tools/sforge.exe\" lessons add", text);
        Assert.Contains("/sforge:lessons", text);
    }

    private Lesson Event(string id, string task, string kind, string scope, DateTimeOffset time,
        string what = "something went wrong", string? fix = null) =>
        new(id, time, _repo.Root, task, "developer", kind, scope, what, null, fix);

    /// <summary>Writes events as a hand-made store file would hold them, one JSON object per line.</summary>
    private void WriteEvents(params Lesson[] events) => WriteEvents(_repo.Root, events);

    private void WriteEvents(string mainRoot, params Lesson[] events)
    {
        var file = LessonStore.FileFor(_root, mainRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var lines = events.Select(e => System.Text.Json.JsonSerializer.Serialize(e with { Repo = mainRoot },
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
        File.AppendAllLines(file, lines);
    }

    /// <summary>A plain git repository whose main folder has a given name.</summary>
    private sealed class NamedRepo : IDisposable
    {
        private readonly string _top = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8]);

        public NamedRepo(string name)
        {
            Root = Path.Combine(_top, name);
            Directory.CreateDirectory(Root);
            var git = new GitRunner(Root);
            git.Run("init", "-q", "-b", "main");
            TempRepo.Configure(git);
            File.WriteAllText(Path.Combine(Root, "README.md"), "# widget\n");
            git.Run("add", ".");
            git.Run("commit", "-q", "-m", "initial");
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_top, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_top, recursive: true);
            }
            catch (IOException)
            {
                // A temp folder left behind does no harm.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
