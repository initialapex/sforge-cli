using Sforge.Core.Git;

namespace Sforge.Core.Tests;

/// <summary><c>sforge close</c> of a study: no commits of its own, a close summary, the report archived.</summary>
public class StudyCloseTests
{
    /// <summary>A study started at an unmerged branch, with an uncommitted trial file and a report holding a close summary.</summary>
    private static string ClosableStudy(StudyWorkspace w)
    {
        w.Repo.Git.Run("checkout", "-q", "-b", "feat/pr-head", "develop");
        w.Repo.Commit(w.Repo.Git, "pr.txt", "pr", "pr change");
        w.Repo.Git.Run("checkout", "-q", "main");
        var worktree = w.Start("study", "review", "--at", "feat/pr-head");
        File.WriteAllText(Path.Combine(worktree, "trial.txt"), "a trial the study discards");
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(extra: StudyWorkspace.CloseSummary));
        return worktree;
    }

    private static string ArchiveOf(StudyWorkspace w, string worktree) =>
        Path.Combine(w.Repo.Root, ".sforge", "archive", StudyWorkspace.IdOf(worktree));

    private static void AssertKept(StudyWorkspace w, string worktree)
    {
        Assert.True(Directory.Exists(worktree));
        Assert.True(w.Repo.Git.BranchExists("study/review"));
        Assert.False(Directory.Exists(ArchiveOf(w, worktree)));
    }

    [Fact]
    [Trait("AC", "study-close.removes")]
    public void Close_RemovesAStudyWithoutOwnCommits_AndArchivesItsReport()
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        var report = File.ReadAllText(StudyWorkspace.ReportPath(worktree));

        var (code, _, error) = StudyWorkspace.Run(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.True(code == 0, error);
        Assert.False(Directory.Exists(worktree));
        Assert.False(w.Repo.Git.BranchExists("study/review"));
        var archive = ArchiveOf(w, worktree);
        Assert.True(File.Exists(Path.Combine(archive, "req.md")));
        Assert.Equal(report, File.ReadAllText(Path.Combine(archive, "report.html")));
        Assert.Contains("status: reported", File.ReadAllText(Path.Combine(archive, "workspace.md")));
    }

    [Fact]
    [Trait("AC", "study-close.refuses")]
    public void Close_RefusesAStudyWithOwnCommits_AndListsThem()
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        w.Repo.Commit(new GitRunner(worktree), "own.txt", "own", "own work");

        var (code, _, error) = StudyWorkspace.Run(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.Equal(1, code);
        Assert.Contains("own work", error);
        AssertKept(w, worktree);
    }

    [Theory]
    [Trait("AC", "study-close.refuses")]
    [InlineData("none")]
    [InlineData("empty")]
    [InlineData("no report")]
    public void Close_RefusesAStudyWithoutACloseSummary(string variant)
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        switch (variant)
        {
            case "none":
                StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report());
                break;
            case "empty":
                StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(extra: """<section id="closing" data-close-summary></section>"""));
                break;
            default:
                File.Delete(StudyWorkspace.ReportPath(worktree));
                break;
        }

        var (code, _, error) = StudyWorkspace.Run(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.Equal(1, code);
        Assert.Contains("data-close-summary", error);
        AssertKept(w, worktree);
    }
}
