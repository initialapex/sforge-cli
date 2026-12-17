using System.Diagnostics;
using Sforge.Core.Git;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>sforge abandon</c> run again after an abandon that could not delete the worktree folder because a process stood
/// in it: the re-run, confirmed again with --yes, finishes the job without touching an archive the first run wrote.
/// </summary>
public class AbandonRerunTests
{
    private const string Branch = "feat/device";
    private const string WorkSubject = "unmerged feature work";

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

    /// <summary>A feat task with one commit that is not merged anywhere.</summary>
    private static string UnmergedFeat(StudyWorkspace w)
    {
        var worktree = w.Start("feat", "device");
        w.Repo.Commit(new GitRunner(worktree), "work.txt", "work", WorkSubject);
        return worktree;
    }

    private static (int Code, string Text) Abandon(StudyWorkspace w, string worktree, params string[] extra)
    {
        var (code, output, error) = StudyWorkspace.Run(w.Repo.Root, ["abandon", StudyWorkspace.IdOf(worktree), .. extra]);
        return (code, output + error);
    }

    /// <summary>Runs the first, confirmed abandon while a process stands in the worktree, and checks the leftover.</summary>
    private static (int Code, string Text) PartialAbandon(StudyWorkspace w, string worktree, FolderHolder holder, params string[] extra)
    {
        var first = Abandon(w, worktree, ["--yes", .. extra]);
        Assert.True(first.Code == 1, first.Text);
        Assert.True(Directory.Exists(worktree), "The locked folder is left behind.");
        Assert.True(w.Repo.Git.BranchExists(Branch), "The branch is left behind.");
        Assert.DoesNotContain(w.Repo.Git.Run("worktree", "list", "--porcelain").Output.Replace('/', '\\'), worktree.Replace('/', '\\'),
            StringComparison.OrdinalIgnoreCase);
        GC.KeepAlive(holder);
        return first;
    }

    private static string ArchiveOf(StudyWorkspace w, string worktree) =>
        Path.Combine(w.Repo.Root, ".sforge", "archive", StudyWorkspace.IdOf(worktree));

    /// <summary>Every file or folder under the main checkout's .sforge folder whose name holds the task id.</summary>
    private static List<string> LocalTraces(StudyWorkspace w, string worktree)
    {
        var local = Path.Combine(w.Repo.Root, ".sforge");
        return Directory.Exists(local)
            ? Directory.EnumerateFileSystemEntries(local, "*", SearchOption.AllDirectories)
                .Where(p => Path.GetFileName(p).Contains(StudyWorkspace.IdOf(worktree), StringComparison.Ordinal))
                .ToList()
            : [];
    }

    /// <summary>Content and last-write time of every file in the archive folder.</summary>
    private static Dictionary<string, (string Text, DateTime Written)> Snapshot(string archive) =>
        Directory.EnumerateFiles(archive, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(archive, f), f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));

    private static void AssertAdvisesRerun(string text, string worktree)
    {
        Assert.Contains("process", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"sforge abandon {StudyWorkspace.IdOf(worktree)}", text, StringComparison.Ordinal);
        Assert.DoesNotContain("git branch -D", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "abandon-rerun.finishes")]
    public void Rerun_WithYes_FinishesAPartialAbandon_AndKeepsNothing()
    {
        using var w = new StudyWorkspace();
        var worktree = UnmergedFeat(w);
        using (var holder = new FolderHolder(worktree))
        {
            PartialAbandon(w, worktree, holder);
        }

        var (code, text) = Abandon(w, worktree, "--yes");

        Assert.True(code == 0, text);
        Assert.Contains(worktree, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Branch, text, StringComparison.Ordinal);
        Assert.False(Directory.Exists(worktree));
        Assert.False(w.Repo.Git.BranchExists(Branch));
        Assert.Empty(LocalTraces(w, worktree));
    }

    [Fact]
    [Trait("AC", "abandon-rerun.asks-again")]
    public void Rerun_WithoutYes_ListsTheUnmergedCommitsAndAsks()
    {
        using var w = new StudyWorkspace();
        var worktree = UnmergedFeat(w);
        using (var holder = new FolderHolder(worktree))
        {
            PartialAbandon(w, worktree, holder);
        }

        var (code, text) = Abandon(w, worktree);

        Assert.True(code == 3, text);
        Assert.Contains(WorkSubject, text, StringComparison.Ordinal);
        Assert.Contains(Branch, text, StringComparison.Ordinal);
        Assert.True(Directory.Exists(worktree));
        Assert.True(w.Repo.Git.BranchExists(Branch));

        var confirmed = Abandon(w, worktree, "--yes");

        Assert.True(confirmed.Code == 0, confirmed.Text);
        Assert.False(w.Repo.Git.BranchExists(Branch));
    }

    [Fact]
    [Trait("AC", "abandon-rerun.still-locked")]
    public void Rerun_WhileAProcessStillStandsInTheFolder_SaysWhyAndAdvisesARerun()
    {
        using var w = new StudyWorkspace();
        var worktree = UnmergedFeat(w);
        using var holder = new FolderHolder(worktree);
        PartialAbandon(w, worktree, holder);

        var (code, text) = Abandon(w, worktree, "--yes");

        Assert.Equal(1, code);
        Assert.DoesNotContain("No workshop", text, StringComparison.Ordinal);
        AssertAdvisesRerun(text, worktree);
        Assert.True(w.Repo.Git.BranchExists(Branch));
    }

    [Fact]
    [Trait("AC", "abandon-rerun.first-failure-advice")]
    public void FirstAbandon_WhenTheFolderIsInUse_SaysWhyAndAdvisesARerun()
    {
        using var w = new StudyWorkspace();
        var worktree = UnmergedFeat(w);
        using var holder = new FolderHolder(worktree);

        var (_, text) = PartialAbandon(w, worktree, holder);

        AssertAdvisesRerun(text, worktree);
        Assert.DoesNotContain("git worktree prune", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "abandon-rerun.keeps-archive")]
    public void Rerun_AfterAnAbandonWithAReason_KeepsTheArchiveAsItWas()
    {
        using var w = new StudyWorkspace();
        var worktree = UnmergedFeat(w);
        using (var holder = new FolderHolder(worktree))
        {
            PartialAbandon(w, worktree, holder, "--reason", "dropped");
        }

        var archive = ArchiveOf(w, worktree);
        Assert.True(File.Exists(Path.Combine(archive, "workspace.md")), "The first abandon wrote the archive.");
        var before = Snapshot(archive);

        var (code, text) = Abandon(w, worktree, "--yes");

        Assert.True(code == 0, text);
        Assert.False(Directory.Exists(worktree));
        Assert.False(w.Repo.Git.BranchExists(Branch));
        var after = Snapshot(archive);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (file, (content, written)) in before)
        {
            Assert.Equal(content, after[file].Text);
            Assert.True(written == after[file].Written, $"{file} was rewritten.");
        }

        Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(archive)!),
            d => Path.GetFileName(d).Contains(StudyWorkspace.IdOf(worktree), StringComparison.Ordinal));
    }

    /// <summary>rerun-record: only a record of a started abandon makes a re-run; a look-alike folder and branch stay.</summary>
    [Fact]
    public void Rerun_WithoutARecord_SaysNoWorkshop()
    {
        using var w = new StudyWorkspace();
        var folder = Path.Combine(w.Repo.Root, ".claude", "worktrees", "20261201-ghost");
        Directory.CreateDirectory(folder);
        w.Repo.Git.Run("branch", "feat/ghost", "develop");

        var (code, output, error) = StudyWorkspace.Run(w.Repo.Root, "abandon", "20261201-ghost", "--yes");

        Assert.Equal(1, code);
        Assert.Contains("No workshop", output + error, StringComparison.Ordinal);
        Assert.True(Directory.Exists(folder));
        Assert.True(w.Repo.Git.BranchExists("feat/ghost"));
    }
}
