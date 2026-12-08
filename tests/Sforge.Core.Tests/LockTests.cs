using System.Text.Json.Nodes;
using Sforge.Core.Git;
using Sforge.Core.Locking;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>Test locking (P-04): the target commit, the three layers, and agreed unlocks.</summary>
public sealed class LockTests : IDisposable
{
    private const string CaseId = "calc.subtract";

    private const string TestFile =
        """
        using Xunit;

        public class CalculatorTests
        {
            private readonly FakeClock _clock = new();

            [Fact]
            [Trait("AC", "calc.subtract")]
            public void Subtract_ReturnsDifference()
            {
                var data = System.IO.File.ReadAllText("TestData/cases.json");
                Assert.Equal(2, Calc.Subtract(Expected(), 3) + _clock.Now - 1);
            }

            private static int Expected() => 5;
        }

        public class FakeClock
        {
            public int Now => 1;
        }
        """;

    private readonly TempRepo _repo = new();
    private readonly string _worktree;
    private readonly GitRunner _git;

    public LockTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "subtract", null, null, new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-subtract");
        _git = new GitRunner(_worktree);
        var req = new Workshop(_worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req).Replace("## Acceptance\n\n",
            $"## Acceptance\n\n### {CaseId}\n- level: auto\n- steps:\n  1. Subtract(5, 3) -> 2\n\n"));
        Write("tests/Calc.Tests/CalculatorTests.cs", TestFile);
        Write("tests/Calc.Tests/TestData/cases.json", "{ \"a\": 5 }");
        Write("src/Calc.cs", "public static class Calc { public static int Subtract(int a, int b) => throw new System.NotImplementedException(); }");
    }

    public void Dispose() => _repo.Dispose();

    private void Write(string path, string content)
    {
        var full = Path.Combine(_worktree, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void Edit(string path, string from, string to)
    {
        var full = Path.Combine(_worktree, path);
        var text = File.ReadAllText(full);
        Assert.Contains(from, text);
        File.WriteAllText(full, text.Replace(from, to));
    }

    private Outcome Target(int exitCode = 1, string output = "Failed: NotImplementedException") =>
        TargetCommand.Run(_worktree, (_, _) => (exitCode, output));

    private Outcome Check() => LockCommands.Check(_worktree, LockCheckMode.WorkingTree, null, null);

    [Fact]
    public void Target_CommitsWithTheTrailersAndMovesToImplement()
    {
        var outcome = Target();

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var body = _git.Run("log", "-1", "--format=%B").Output;
        Assert.Contains("Sforge-Target: 20261206-subtract", body);
        Assert.Contains($"Sforge-Case: {CaseId}", body);
        Assert.Equal(Phases.Implement, ReqFile.Load(new Workshop(_worktree).ReqPath).Phase);
        Assert.True(File.Exists(Path.Combine(_worktree, ".sforge", "evidence", "target", CaseId + ".log")));
    }

    [Theory]
    [InlineData(0, "Passed!", "passes already")]
    [InlineData(1, "error CS0103: The name 'Calc' does not exist", "build failed")]
    [InlineData(1, "No test matches the given testcase filter", "no test ran")]
    public void Target_RefusesTheWrongKindOfRed(int exitCode, string output, string reason)
    {
        var outcome = Target(exitCode, output);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains(reason, outcome.Message);
        Assert.DoesNotContain("Sforge-Target", _git.Run("log", "-1", "--format=%B").Output);
    }

    [Fact]
    public void Target_NeedsATaggedTestForEveryAutoCase()
    {
        Edit("tests/Calc.Tests/CalculatorTests.cs", "[Trait(\"AC\", \"calc.subtract\")]", string.Empty);
        var outcome = Target();
        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("calc.subtract", outcome.Message);
    }

    [Fact]
    public void Lock_CoversTheTestItsHelpersAndItsData()
    {
        Target();

        var list = LockCommands.List(_worktree, null);

        Assert.Contains("CalculatorTests.Subtract_ReturnsDifference", list.Message);
        Assert.Contains("CalculatorTests.Expected", list.Message);
        Assert.Contains("CalculatorTests._clock", list.Message);
        Assert.Contains("::FakeClock", list.Message);
        Assert.Contains("tests/Calc.Tests/TestData/cases.json", list.Message);
        Assert.DoesNotContain("src/Calc.cs", list.Message);
    }

    [Fact]
    public void AllowedChanges_PassTheCheck()
    {
        Target();

        // Formatting and comments, a new test in the same file, and the implementation itself.
        Edit("tests/Calc.Tests/CalculatorTests.cs", "Assert.Equal(2, Calc.Subtract(Expected(), 3) + _clock.Now - 1);",
            "// The difference.\n        Assert.Equal( 2,  Calc.Subtract(Expected(), 3) + _clock.Now - 1 );");
        Edit("tests/Calc.Tests/CalculatorTests.cs", "private static int Expected", "[Fact] public void Extra() { }\n    private static int Expected");
        Write("src/Calc.cs", "public static class Calc { public static int Subtract(int a, int b) => a - b; }");

        Assert.Equal(ExitCodes.Ok, Check().ExitCode);
    }

    [Theory]
    [InlineData("tests/Calc.Tests/CalculatorTests.cs", "Assert.Equal(2,", "Assert.NotEqual(0,", "Subtract_ReturnsDifference")]
    [InlineData("tests/Calc.Tests/CalculatorTests.cs", "=> 5;", "=> 6;", "CalculatorTests.Expected")]
    [InlineData("tests/Calc.Tests/CalculatorTests.cs", "public int Now => 1;", "public int Now => 2;", "FakeClock")]
    [InlineData("tests/Calc.Tests/CalculatorTests.cs", "[Fact]\n    [Trait", "[Fact(Skip = \"flaky\")]\n    [Trait", "Subtract_ReturnsDifference")]
    [InlineData("tests/Calc.Tests/TestData/cases.json", "5", "6", "cases.json")]
    public void ChangesToLockedItems_FailTheCheck(string file, string from, string to, string item)
    {
        Target();
        Edit(file, from, to);

        var outcome = Check();

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains(item, outcome.Message);
        Assert.Contains("Sforge-Unlock", outcome.Message);
    }

    [Fact]
    public void RemovingALockedTest_FailsTheCheck()
    {
        Target();
        Edit("tests/Calc.Tests/CalculatorTests.cs", "Subtract_ReturnsDifference", "Renamed");
        Assert.Contains("removed", Check().Message);
    }

    [Fact]
    public void AnAgreedUnlock_MovesTheBaselineOfThatItemOnly()
    {
        Target();
        Edit("tests/Calc.Tests/CalculatorTests.cs", "=> 5;", "=> 6;");
        _git.Run("add", "-A");
        _git.Run("commit", "-q", "-m", "test: correct the expected value",
            "-m", "Sforge-Unlock: CalculatorTests.Expected; the requirement says 6");

        Assert.Equal(ExitCodes.Ok, Check().ExitCode);

        Edit("tests/Calc.Tests/CalculatorTests.cs", "public int Now => 1;", "public int Now => 2;");
        Assert.Contains("FakeClock", Check().Message);
    }

    [Fact]
    [Trait("AC", "lock.check-names-agreed-changes")]
    public void AnAgreedUnlock_IsNamedInTheCheckMessage()
    {
        Target();
        Assert.Matches(@"^\d+ locked items unchanged since [0-9a-f]{7}\.$", Check().Message);

        Edit("tests/Calc.Tests/CalculatorTests.cs", "=> 5;", "=> 6;");
        _git.Run("add", "-A");
        _git.Run("commit", "-q", "-m", "test: correct the expected value",
            "-m", "Sforge-Unlock: CalculatorTests.Expected; the requirement says 6");
        var outcome = Check();

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        Assert.Matches(@"^\d+ locked items unchanged since [0-9a-f]{7}, counting 1 agreed change\(s\) \(Sforge-Unlock\): CalculatorTests\.Expected\.$",
            outcome.Message);
    }

    [Fact]
    public void StagedCheck_AcceptsAnUnlockTrailerInTheNewMessage()
    {
        Target();
        Edit("tests/Calc.Tests/CalculatorTests.cs", "=> 5;", "=> 6;");
        _git.Run("add", "-A");
        var message = Path.Combine(_worktree, ".sforge", "MSG");
        File.WriteAllText(message, "test: fix\n\nSforge-Unlock: CalculatorTests.Expected; agreed\n");
        var without = Path.Combine(_worktree, ".sforge", "MSG2");
        File.WriteAllText(without, "test: fix\n");

        Assert.Equal(ExitCodes.Ok, LockCommands.Check(_worktree, LockCheckMode.Staged, null, message).ExitCode);
        Assert.Equal(ExitCodes.Error, LockCommands.Check(_worktree, LockCheckMode.Staged, null, without).ExitCode);
    }

    [Fact]
    public void NothingIsLocked_BeforeTheTarget() =>
        Assert.Contains("nothing is locked", Check().Message);

    [Fact]
    public void PreEditHook_AsksForALockedTestAndAllowsOtherEdits()
    {
        Target();
        var file = Path.Combine(_worktree, "tests", "Calc.Tests", "CalculatorTests.cs");
        string Input(string from, string to) => new JsonObject
        {
            ["tool_name"] = "Edit",
            ["cwd"] = _worktree,
            ["tool_input"] = new JsonObject { ["file_path"] = file, ["old_string"] = from, ["new_string"] = to },
        }.ToJsonString();

        var ask = LockCommands.PreEdit(Input("Assert.Equal(2,", "Assert.True(true || 2 ==" ));
        Assert.NotNull(ask);
        Assert.Contains("\"permissionDecision\":\"ask\"", ask);
        Assert.Contains("Subtract_ReturnsDifference", ask);

        Assert.Null(LockCommands.PreEdit(Input("private static int Expected", "[Fact] public void Extra() { }\n    private static int Expected")));
        Assert.Null(LockCommands.PreEdit(new JsonObject
        {
            ["tool_name"] = "Write",
            ["cwd"] = _worktree,
            ["tool_input"] = new JsonObject { ["file_path"] = Path.Combine(_worktree, "src", "Calc.cs"), ["content"] = "x" },
        }.ToJsonString()));
    }
}
