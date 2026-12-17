using Sforge.Core.Git;

namespace Sforge.Core.Tests;

/// <summary><c>sforge start --type study [--at &lt;ref&gt;]</c> and the phases of a study.</summary>
public class StudyStartTests
{
    [Fact]
    [Trait("AC", "study-type.start")]
    public void Start_Study_BranchesAsStudy_StartsAtPlan_RecordsTheStartCommit()
    {
        using var w = new StudyWorkspace();
        var baseSha = w.Repo.Git.Run("rev-parse", "develop").Output.Trim();

        var worktree = w.Start("study", "sample");

        Assert.Equal("study/sample", new GitRunner(worktree).Run("branch", "--show-current").Output.Trim());
        var req = StudyWorkspace.Req(worktree);
        Assert.Equal("study", req.Type);
        Assert.Equal("plan", req.Phase);
        Assert.Equal(baseSha, req.Get("at"));
        Assert.Equal(40, baseSha.Length);

        var steps = StudyWorkspace.Steps(worktree);
        Assert.Equal(StudyWorkspace.StudyStepIds, steps.Select(s => s.Id));
        Assert.StartsWith("Phase `work`", steps.Single(s => s.Id == "4").Text);
    }

    [Fact]
    [Trait("AC", "study-type.start-at")]
    public void Start_StudyAtARef_ChecksOutThatCommit()
    {
        using var w = new StudyWorkspace();
        w.Repo.Git.Run("checkout", "-q", "-b", "feat/pr-head", "develop");
        w.Repo.Commit(w.Repo.Git, "pr.txt", "pr", "pr change");
        w.Repo.Git.Run("checkout", "-q", "main");
        var head = w.Repo.Git.Run("rev-parse", "feat/pr-head").Output.Trim();

        var worktree = w.Start("study", "review", "--at", "feat/pr-head");

        var git = new GitRunner(worktree);
        Assert.Equal(head, git.Run("rev-parse", "HEAD").Output.Trim());
        Assert.Equal("study/review", git.Run("branch", "--show-current").Output.Trim());
        Assert.Equal(head, StudyWorkspace.Req(worktree).Get("at"));
    }

    [Fact]
    [Trait("AC", "study-type.start-at")]
    public void Start_AtAnUnknownRef_CreatesNothing()
    {
        using var w = new StudyWorkspace();

        var (code, _, error) = StudyWorkspace.Run(w.Repo.Root, "start", "--type", "study", "--name", "bad", "--plugin", w.Plugin, "--at", "no-such-ref");

        Assert.Equal(1, code);
        Assert.Contains("no-such-ref", error);
        Assert.False(w.Repo.Git.BranchExists("study/bad"));
        var worktrees = Path.Combine(w.Repo.Root, ".claude", "worktrees");
        Assert.False(Directory.Exists(worktrees) && Directory.EnumerateDirectories(worktrees, "*-bad").Any());
    }

    [Fact]
    [Trait("AC", "study-type.start-at")]
    public void Start_AtForAnotherType_IsRefused()
    {
        using var w = new StudyWorkspace();
        w.Repo.Git.Run("branch", "feat/pr-head", "develop");

        var (code, _, error) = StudyWorkspace.Run(w.Repo.Root, "start", "--type", "feat", "--name", "x", "--plugin", w.Plugin, "--at", "feat/pr-head");

        Assert.Equal(1, code);
        Assert.Contains("--at", error);
        Assert.Contains("study", error);
        Assert.False(w.Repo.Git.BranchExists("feat/x"));
    }

    [Fact]
    [Trait("AC", "study-type.phases")]
    public void PhaseSet_InAStudy_AcceptsOnlyPlanWorkReport()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "sample");

        Assert.Equal(0, StudyWorkspace.Run(worktree, "phase", "set", "work").Code);
        var (code, _, error) = StudyWorkspace.Run(worktree, "phase", "set", "target");

        Assert.Equal(1, code);
        Assert.Contains("plan", error);
        Assert.Contains("work", error);
        Assert.Contains("report", error);
        Assert.Equal("work", StudyWorkspace.Req(worktree).Phase);
    }

    [Fact]
    [Trait("AC", "study-type.phases")]
    public void PhaseSet_InAFeat_RefusesTheStudyPhases()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("feat", "x");

        var (code, _, error) = StudyWorkspace.Run(worktree, "phase", "set", "plan");

        Assert.Equal(1, code);
        Assert.Contains("spec", error);
        Assert.Contains("integrate", error);
        Assert.Equal(0, StudyWorkspace.Run(worktree, "phase", "set", "target").Code);
        Assert.Equal("target", StudyWorkspace.Req(worktree).Phase);
    }
}
