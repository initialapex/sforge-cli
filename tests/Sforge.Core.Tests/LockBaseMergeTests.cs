using Sforge.Core.Git;
using Sforge.Core.Locking;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// Test locking after the task branch merges its base: two tasks lock tests that share a fake, the other task's
/// target is merged into origin/develop first, and this task merges origin/develop while its local develop lags.
/// </summary>
public sealed class LockBaseMergeTests : IDisposable
{
    private const string TaskId = "20261206-subtract";
    private const string OtherTaskId = "20261206-add";

    private const string SubtractTests =
        """
        using Xunit;

        public class CalculatorTests
        {
            [Fact]
            [Trait("AC", "calc.subtract")]
            public void Subtract_ReturnsDifference()
            {
                Assert.Equal(2, Calc.Subtract(5, 3) + new FakeClock().Now - 1);
            }
        }
        """;

    private const string FakeClockV1 =
        """
        public class FakeClock
        {
            public int Now => 1;
        }
        """;

    private const string FakeClockV2 =
        """
        public class FakeClock
        {
            public int Now => 1;

            public int Later => 2;
        }
        """;

    private const string AddTests =
        """
        using Xunit;

        public class AddTests
        {
            [Fact]
            [Trait("AC", "calc.add")]
            public void Add_ReturnsSum()
            {
                Assert.Equal(8, Calc.Add(5, 3) + new FakeClock().Later - 2);
            }
        }
        """;

    private readonly TempRepo _repo = new();
    private readonly string _worktree;
    private readonly GitRunner _git;
    private readonly GitRunner _other;
    private readonly string _target;

    public LockBaseMergeTests()
    {
        _repo.SetUpSforge();
        Write(_repo.Git, "tests/Calc.Tests/FakeClock.cs", FakeClockV1);
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Git.Run("add", ".");
        _repo.Git.Run("commit", "-q", "-m", "test: add the shared fake clock");
        var bare = _repo.AddOrigin();
        _repo.Git.Run("push", "-q", "origin", "develop");
        _repo.Git.Run("checkout", "-q", "main");

        // This task: its target locks the subtract test and the shared fake.
        TaskService.Start(new StartOptions(_repo.Root, "feat", "subtract", null, null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", TaskId);
        _git = new GitRunner(_worktree);
        var req = new Workshop(_worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req).Replace("## Acceptance\n\n",
            "## Acceptance\n\n### calc.subtract\n- level: auto\n- steps:\n  1. Subtract(5, 3) -> 2\n\n"));
        Write(_git, "tests/Calc.Tests/CalculatorTests.cs", SubtractTests);
        Write(_git, "src/Calc.cs", "public static class Calc { public static int Subtract(int a, int b) => throw new System.NotImplementedException(); }");
        Assert.Equal(ExitCodes.Ok, TargetCommand.Run(_worktree, (_, _) => (1, "Failed: NotImplementedException")).ExitCode);
        _target = _git.Run("rev-parse", "HEAD").Output;

        // The other task, newer than this task's target: its target changes the shared fake, an agreed unlock
        // follows, and its PR is merged into origin/develop. The local develop of this checkout is not updated.
        Thread.Sleep(1100);
        _other = _repo.CloneOrigin(bare);
        _other.Run("checkout", "-q", "develop");
        _other.Run("checkout", "-q", "-b", "feat/add");
        Write(_other, "tests/Calc.Tests/AddTests.cs", AddTests);
        Write(_other, "tests/Calc.Tests/FakeClock.cs", FakeClockV2);
        _other.Run("add", ".");
        _other.Run("commit", "-q", "-m", "test(calc): add", "-m", $"Sforge-Target: {OtherTaskId}\nSforge-Case: calc.add");
        Write(_other, "tests/Calc.Tests/AddTests.cs", AddTests.Replace("- 2", "- 1 - 1"));
        _other.Run("add", ".");
        _other.Run("commit", "-q", "-m", "test(calc): reword", "-m", "Sforge-Unlock: Add_ReturnsSum; agreed rewording");
        _other.Run("checkout", "-q", "develop");
        _other.Run("merge", "-q", "--no-ff", "--no-verify", "-m", "Merge feat/add", "feat/add");
        _other.Run("push", "-q", "origin", "develop");
        _git.Run("fetch", "-q", "origin");
    }

    public void Dispose() => _repo.Dispose();

    private static void Write(GitRunner git, string path, string content)
    {
        var full = Path.Combine(git.WorkingDirectory, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void MergeBase() => _git.Run("merge", "-q", "--no-verify", "--no-edit", "origin/develop");

    private Outcome Check(LockCheckMode mode = LockCheckMode.WorkingTree) => LockCommands.Check(_worktree, mode, null, null);

    [Fact]
    [Trait("AC", "lock.first-parent-baseline")]
    public void AfterMergingTheBase_TheBaselineIsThisTasksOwnTarget()
    {
        MergeBase();

        var list = LockCommands.List(_worktree, null);

        Assert.Equal(ExitCodes.Ok, list.ExitCode);
        Assert.Contains($"Locked since {_target[..7]} ({TaskId})", list.Message);
        Assert.Contains("CalculatorTests.Subtract_ReturnsDifference", list.Message);
        Assert.DoesNotContain("AddTests", list.Message);
    }

    [Fact]
    [Trait("AC", "lock.first-parent-baseline")]
    public void AfterMergingTheBase_EditingThisTasksLockedTestFailsTheCheck()
    {
        MergeBase();
        Write(_git, "tests/Calc.Tests/CalculatorTests.cs", SubtractTests.Replace("Assert.Equal(2,", "Assert.Equal(3,"));

        var outcome = Check();

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains($"target commit {_target[..7]} ({TaskId})", outcome.Message);
        Assert.Contains("Subtract_ReturnsDifference", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lock.first-parent-baseline")]
    public void AnotherTasksUnlocks_DoNotCountForThisTask()
    {
        MergeBase();

        var outcome = Check(LockCheckMode.Head);

        Assert.DoesNotContain("Add_ReturnsSum", outcome.Message);
        Assert.DoesNotContain("agreed change", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lock.base-merge-changes")]
    public void TheMergeCommitHook_AcceptsLockedItemsThatTheBaseChanged()
    {
        _git.Run("merge", "-q", "--no-commit", "--no-ff", "origin/develop");

        var outcome = Check(LockCheckMode.Staged);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
    }

    [Fact]
    [Trait("AC", "lock.base-merge-changes")]
    public void AfterMergingTheBase_TheChecksPass()
    {
        MergeBase();

        Assert.Equal(ExitCodes.Ok, Check().ExitCode);
        Assert.Equal(ExitCodes.Ok, Check(LockCheckMode.Head).ExitCode);
    }

    [Fact]
    [Trait("AC", "lock.base-merge-changes")]
    public void AfterMergingTheBase_EditingASharedLockedItemFailsTheCheck()
    {
        MergeBase();
        Write(_git, "tests/Calc.Tests/FakeClock.cs", FakeClockV2.Replace("Now => 1", "Now => 0"));

        var outcome = Check();

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("FakeClock", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lock.base-merge-changes")]
    public void TheMergeCommitHook_AcceptsABaseChangeOfASharedHelperThatNoTaggedTestThereUses()
    {
        // On the base, the add test stops using the fake and an untagged commit then changes the fake.
        Write(_other, "tests/Calc.Tests/AddTests.cs", AddTests.Replace(" + new FakeClock().Later - 2", string.Empty));
        Write(_other, "tests/Calc.Tests/FakeClock.cs", FakeClockV2.Replace("Later => 2", "Later => 2;\n\n    public int Earlier => 0"));
        _other.Run("add", ".");
        _other.Run("commit", "-q", "-m", "refactor(test): simplify the add test and extend the fake clock");
        _other.Run("push", "-q", "origin", "develop");
        _git.Run("fetch", "-q", "origin");
        _git.Run("merge", "-q", "--no-commit", "--no-ff", "origin/develop");

        var outcome = Check(LockCheckMode.Staged);

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }

    [Fact]
    [Trait("AC", "lock.base-merge-changes")]
    public void AMergeThatDeletesThisTasksOwnLockedTest_FailsTheCheck()
    {
        // The base never had this test, so its absence on the merged side is no change the base made.
        _git.Run("merge", "-q", "--no-commit", "--no-ff", "origin/develop");
        _git.Run("rm", "-q", "tests/Calc.Tests/CalculatorTests.cs");

        var outcome = Check(LockCheckMode.Staged);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Subtract_ReturnsDifference", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lock.base-merge-changes")]
    public void AMergeThatChangesALockedItemBeyondBothSides_FailsTheCheck()
    {
        _git.Run("merge", "-q", "--no-commit", "--no-ff", "origin/develop");
        Write(_git, "tests/Calc.Tests/FakeClock.cs", FakeClockV2.Replace("Later => 2", "Later => 3"));
        _git.Run("add", ".");

        var outcome = Check(LockCheckMode.Staged);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("FakeClock", outcome.Message);
    }
}
