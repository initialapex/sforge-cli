using System.Diagnostics;
using Sforge.Core.Git;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>sforge close</c> run again after a close that could not delete the worktree folder because a process stood in it:
/// the re-run finishes the job without a second archive, under the same safety checks as a first close.
/// </summary>
public class CloseRerunTests
{
    private const string StudyBranch = "study/review";

    /// <summary>A process whose working directory is <paramref name="folder"/>, so Windows refuses to delete the folder.</summary>
    private sealed class FolderHolder : IDisposable
    {
        private readonly Process _process;

        public FolderHolder(string folder)
        {
            var start = new ProcessStartInfo("ping.exe", "-n 300 127.0.0.1")
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            _process = Process.Start(start)!;
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }

            _process.WaitForExit();
            _process.Dispose();
        }
    }

    /// <summary>A study ready to close: started at an unmerged branch, with a report that holds a close summary.</summary>
    private static string ClosableStudy(StudyWorkspace w)
    {
        w.Repo.Git.Run("checkout", "-q", "-b", "feat/pr-head", "develop");
        w.Repo.Commit(w.Repo.Git, "pr.txt", "pr", "pr change");
        w.Repo.Git.Run("checkout", "-q", "main");
        var worktree = w.Start("study", "review", "--at", "feat/pr-head");
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(extra: StudyWorkspace.CloseSummary));
        return worktree;
    }

    /// <summary>A feat task whose branch is merged into develop.</summary>
    private static string MergedFeat(StudyWorkspace w)
    {
        var worktree = w.Start("feat", "device");
        w.Repo.Commit(new GitRunner(worktree), "work.txt", "work", "feature work");
        w.Repo.Git.Run("checkout", "-q", "develop");
        w.Repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", "feat/device");
        return worktree;
    }

    private static string ArchiveRoot(StudyWorkspace w) => Path.Combine(w.Repo.Root, ".sforge", "archive");

    private static string ArchiveOf(StudyWorkspace w, string worktree) => Path.Combine(ArchiveRoot(w), StudyWorkspace.IdOf(worktree));

    private static (int Code, string Text) Close(StudyWorkspace w, string worktree)
    {
        var (code, output, error) = StudyWorkspace.Run(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));
        return (code, output + error);
    }

    /// <summary>Runs the first close while a process stands in the worktree, and checks the leftover it describes.</summary>
    private static (int Code, string Text) PartialClose(StudyWorkspace w, string worktree, string branch, FolderHolder holder)
    {
        var first = Close(w, worktree);
        Assert.True(first.Code == 1, first.Text);
        Assert.True(Directory.Exists(worktree), "The locked folder is left behind.");
        Assert.True(w.Repo.Git.BranchExists(branch), "The branch is left behind.");
        Assert.True(File.Exists(Path.Combine(ArchiveOf(w, worktree), "req.md")), "The first close wrote the archive.");
        GC.KeepAlive(holder);
        return first;
    }

    /// <summary>Content and last-write time of every file in the archive folder.</summary>
    private static Dictionary<string, (string Text, DateTime Written)> Snapshot(string archive) =>
        Directory.EnumerateFiles(archive, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(archive, f), f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));

    private static void AssertSameArchive(Dictionary<string, (string Text, DateTime Written)> before, string archive)
    {
        var after = Snapshot(archive);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (file, (text, written)) in before)
        {
            Assert.Equal(text, after[file].Text);
            Assert.True(written == after[file].Written, $"{file} was rewritten.");
        }
    }

    private static void AssertOneArchiveFolder(StudyWorkspace w, string worktree) =>
        Assert.Single(Directory.GetDirectories(ArchiveRoot(w)), d => Path.GetFileName(d).Contains(StudyWorkspace.IdOf(worktree), StringComparison.Ordinal));

    private static void AssertAdvisesRerun(string text, string worktree)
    {
        Assert.Contains("process", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"sforge close {StudyWorkspace.IdOf(worktree)}", text, StringComparison.Ordinal);
        Assert.DoesNotContain("git branch -D", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "close-rerun.finishes-study")]
    public void Rerun_FinishesAPartiallyClosedStudy_WithoutASecondArchive()
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        var report = File.ReadAllText(StudyWorkspace.ReportPath(worktree));
        using (var holder = new FolderHolder(worktree))
        {
            PartialClose(w, worktree, StudyBranch, holder);
        }

        var archive = ArchiveOf(w, worktree);
        var before = Snapshot(archive);

        var (code, text) = Close(w, worktree);

        Assert.True(code == 0, text);
        Assert.Contains(worktree, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(StudyBranch, text, StringComparison.Ordinal);
        Assert.False(Directory.Exists(worktree));
        Assert.False(w.Repo.Git.BranchExists(StudyBranch));
        AssertSameArchive(before, archive);
        Assert.Equal(report, File.ReadAllText(Path.Combine(archive, "report.html")));
        AssertOneArchiveFolder(w, worktree);
    }

    [Fact]
    [Trait("AC", "close-rerun.finishes-task")]
    public void Rerun_FinishesAPartiallyClosedMergedTask_WithoutASecondArchive()
    {
        using var w = new StudyWorkspace();
        var worktree = MergedFeat(w);
        using (var holder = new FolderHolder(worktree))
        {
            PartialClose(w, worktree, "feat/device", holder);
        }

        var archive = ArchiveOf(w, worktree);
        Assert.Contains("status: merged", File.ReadAllText(Path.Combine(archive, "workspace.md")));
        var before = Snapshot(archive);

        var (code, text) = Close(w, worktree);

        Assert.True(code == 0, text);
        Assert.Contains(worktree, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("feat/device", text, StringComparison.Ordinal);
        Assert.False(Directory.Exists(worktree));
        Assert.False(w.Repo.Git.BranchExists("feat/device"));
        AssertSameArchive(before, archive);
        AssertOneArchiveFolder(w, worktree);
    }

    [Fact]
    [Trait("AC", "close-rerun.refuses-own-commits")]
    public void Rerun_RefusesAStudyWhoseBranchGainedOwnCommits()
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        using (var holder = new FolderHolder(worktree))
        {
            PartialClose(w, worktree, StudyBranch, holder);
        }

        // A commit on the branch made after the partial close, without a worktree.
        var tip = w.Repo.Git.Run("rev-parse", StudyBranch).Output.Trim();
        var tree = w.Repo.Git.Run("rev-parse", tip + "^{tree}").Output.Trim();
        var own = w.Repo.Git.Run("commit-tree", tree, "-p", tip, "-m", "own work after close").Output.Trim();
        w.Repo.Git.Run("update-ref", "refs/heads/" + StudyBranch, own);
        var archive = ArchiveOf(w, worktree);
        var before = Snapshot(archive);

        var (code, text) = Close(w, worktree);

        Assert.Equal(1, code);
        Assert.Contains("own work after close", text, StringComparison.Ordinal);
        Assert.True(w.Repo.Git.BranchExists(StudyBranch));
        Assert.True(Directory.Exists(worktree));
        AssertSameArchive(before, archive);
    }

    [Fact]
    [Trait("AC", "close-rerun.still-locked")]
    public void Rerun_WhileAProcessStillStandsInTheFolder_SaysWhyAndAdvisesARerun()
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        using var holder = new FolderHolder(worktree);
        PartialClose(w, worktree, StudyBranch, holder);
        var archive = ArchiveOf(w, worktree);
        var before = Snapshot(archive);

        var (code, text) = Close(w, worktree);

        Assert.Equal(1, code);
        Assert.DoesNotContain("No workshop", text, StringComparison.Ordinal);
        AssertAdvisesRerun(text, worktree);
        Assert.True(w.Repo.Git.BranchExists(StudyBranch));
        AssertSameArchive(before, archive);
    }

    [Fact]
    [Trait("AC", "close-rerun.first-failure-advice")]
    public void FirstClose_WhenTheFolderIsInUse_SaysWhyAndAdvisesARerun()
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        using var holder = new FolderHolder(worktree);

        var (_, text) = PartialClose(w, worktree, StudyBranch, holder);

        AssertAdvisesRerun(text, worktree);
    }

    [Fact]
    [Trait("AC", "close-rerun.already-closed")]
    public void Close_OfAFullyClosedStudy_SaysItIsAlreadyClosed()
    {
        using var w = new StudyWorkspace();
        var worktree = ClosableStudy(w);
        var first = Close(w, worktree);
        Assert.True(first.Code == 0, first.Text);
        var archive = ArchiveOf(w, worktree);
        var before = Snapshot(archive);

        var (code, text) = Close(w, worktree);

        Assert.True(code == 0, text);
        Assert.Contains("already closed", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(archive, text, StringComparison.OrdinalIgnoreCase);
        AssertSameArchive(before, archive);
        AssertOneArchiveFolder(w, worktree);
    }
}
