using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary><c>sforge pr body</c> run again: filled and hand-added sections survive, and the commit list is the task's own.</summary>
public sealed class PrBodyRerunTests : IDisposable
{
    private const string WhatChangedPlaceholder = "<!-- sforge: fill in the behavior that changed, not a file list. -->";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private readonly TempRepo _repo = new();
    private readonly string _worktree;
    private readonly GitRunner _git;
    private readonly string _bodyPath;

    public PrBodyRerunTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "fix", "panel", "Status panel", null, Now));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261206-panel");
        _git = new GitRunner(_worktree);
        _bodyPath = Path.Combine(_worktree, ".sforge", "pr-body.md");
        var req = new Workshop(_worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req)
            .Replace("## Goal\n\n", "## Goal\n\nOperators see the device status at a glance.\n")
            .Replace("## Acceptance\n\n", "## Acceptance\n\n### panel.rows\n- level: auto\n- steps:\n  1. a -> b\n\n"));
        File.WriteAllText(Path.Combine(_worktree, "test.txt"), "test");
        _git.Run("add", "test.txt");
        _git.Run("commit", "-q", "-m", "test: lock panel rows", "-m", "Sforge-Target: 20261206-panel\nSforge-Case: panel.rows");
        _repo.Commit(_git, "fix.txt", "fix", "fix: show one row per device");
    }

    public void Dispose() => _repo.Dispose();

    private string Body()
    {
        PrCommands.Body(_worktree);
        return File.ReadAllText(_bodyPath);
    }

    private void Record(string result) =>
        VerifyResults.Record(_worktree, "panel.rows", result, null, ".sforge/evidence/panel.rows", null, Now);

    private static string Section(string body, string heading)
    {
        var start = body.IndexOf($"## {heading}\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"The body has no '## {heading}' section:\n{body}");
        var next = body.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        return next < 0 ? body[start..] : body[start..next];
    }

    [Fact]
    [Trait("AC", "pr-body.rerun-keeps-edits")]
    public void ARerun_KeepsFilledAndAddedSections_AndRegeneratesWhyAndVerification()
    {
        Record("FAIL");
        var first = Body();
        var edited = first
            .Replace(WhatChangedPlaceholder, "Each device has its own row, with its status.")
            .Replace("## Tradeoffs\n", "## Notes\n\nA note written by hand.\n\n## Tradeoffs\n");
        Assert.NotEqual(first, edited);
        File.WriteAllText(_bodyPath, edited);

        _repo.Commit(_git, "second.txt", "second", "fix: keep the selection");
        Record("PASS");
        var second = Body();

        Assert.Equal("## What changed\n\nEach device has its own row, with its status.\n", Section(second, "What changed").TrimEnd() + "\n");
        Assert.Equal("## Notes\n\nA note written by hand.\n", Section(second, "Notes").TrimEnd() + "\n");
        Assert.True(second.IndexOf("## What changed", StringComparison.Ordinal) < second.IndexOf("## Notes", StringComparison.Ordinal)
            && second.IndexOf("## Notes", StringComparison.Ordinal) < second.IndexOf("## Tradeoffs", StringComparison.Ordinal),
            $"Notes left its place between What changed and Tradeoffs:\n{second}");
        Assert.Contains("<!-- sforge: rejected alternatives", Section(second, "Tradeoffs"));
        Assert.Contains("<!-- sforge: other features this could affect", Section(second, "Blast Radius"));
        Assert.Contains("Operators see the device status at a glance.", Section(second, "Why"));
        var verification = Section(second, "Verification");
        Assert.Contains("| `panel.rows` | auto | PASS |", verification);
        Assert.DoesNotContain("FAIL", verification);
        Assert.Contains("fix: keep the selection", verification);

        var withoutBlastRadius = second.Remove(second.IndexOf("## Blast Radius", StringComparison.Ordinal), Section(second, "Blast Radius").Length + 1);
        File.WriteAllText(_bodyPath, withoutBlastRadius);
        var third = Body();

        Assert.DoesNotContain("## Blast Radius", third);
        Assert.Contains("## Why\n", third);
        Assert.Contains("## Verification\n", third);
        Assert.Contains("Each device has its own row, with its status.", third);
        Assert.Contains("A note written by hand.", third);
    }

    [Fact]
    [Trait("AC", "pr-body.first-parent-commits")]
    public void AfterMergingDevelop_TheCommitListHoldsOnlyTheTasksOwnCommits()
    {
        _repo.Git.Run("checkout", "-q", "develop");
        _repo.Commit(_repo.Git, "develop.txt", "develop", "feat: only on develop");
        _git.Run("merge", "-q", "--no-edit", "develop");
        _repo.Commit(_git, "second.txt", "second", "fix: keep the selection");

        var verification = Section(Body(), "Verification");

        Assert.Contains("fix: show one row per device", verification);
        Assert.Contains("fix: keep the selection", verification);
        Assert.DoesNotContain("only on develop", verification);
        Assert.DoesNotContain("Merge branch", verification);
    }
}
