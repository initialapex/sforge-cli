using System.Diagnostics;
using System.Text.Json.Nodes;
using Sforge.Core.Git;
using Sforge.Core.Guard;
using Sforge.Core.Release;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// The commands that delete a worktree look for uncommitted work first: close refuses and lists it, release finish
/// refuses, and the abandon preview shows it. A state that cannot be read never counts as clean.
/// </summary>
public class UncommittedWorkTests
{
    private const string Discard = "--discard-uncommitted";
    private const string Branch = "fix/device";

    /// <summary>A fix task with the tracked files README.md and work.txt, whose branch is merged into develop unless asked otherwise.</summary>
    private static string Fix(StudyWorkspace w, bool merged = true)
    {
        var worktree = w.Start("fix", "device");
        w.Repo.Commit(new GitRunner(worktree), "work.txt", "work", "device work");
        if (merged)
        {
            w.Repo.Git.Run("checkout", "-q", "develop");
            w.Repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", Branch);
        }

        return worktree;
    }

    /// <summary>One changed tracked file (work.txt) and one new file (new.txt).</summary>
    private static void MakeDirty(string worktree)
    {
        File.WriteAllText(Path.Combine(worktree, "work.txt"), "changed");
        File.WriteAllText(Path.Combine(worktree, "new.txt"), "new");
    }

    private static readonly (string, string)[] DirtyFiles = [("new.txt", "untracked"), ("work.txt", "modified")];

    private static string ArchiveOf(StudyWorkspace w, string worktree) =>
        Path.Combine(w.Repo.Root, ".sforge", "archive", StudyWorkspace.IdOf(worktree));

    private static void AssertKept(StudyWorkspace w, string worktree)
    {
        Assert.True(File.Exists(Path.Combine(worktree, ".sforge", "req.md")));
        Assert.True(w.Repo.Git.BranchExists(Branch));
        Assert.False(Directory.Exists(ArchiveOf(w, worktree)), "A refused command writes no archive.");
    }

    private static void AssertRemoved(StudyWorkspace w, string worktree, string branch = Branch)
    {
        Assert.False(Directory.Exists(worktree));
        Assert.False(w.Repo.Git.BranchExists(branch));
    }

    private static int Code(JsonObject result) => result["exitCode"]!.GetValue<int>();

    private static string Message(JsonObject result) => result["message"]!.GetValue<string>();

    /// <summary>The path and status pairs of a file list in the data, ordered by path.</summary>
    private static (string Path, string Status)[] Files(JsonObject result, string field)
    {
        var list = result["data"]?[field] as JsonArray;
        Assert.True(list is not null, $"data.{field} is not a list: {result.ToJsonString()}");
        return [.. list.Select(f => (f!["path"]!.GetValue<string>(), f["status"]!.GetValue<string>())).OrderBy(f => f.Item1, StringComparer.Ordinal)];
    }

    private static string IndexOf(string worktree) =>
        Path.Combine(new GitRunner(worktree).Run("rev-parse", "--absolute-git-dir").Output, "index");

    [Fact]
    [Trait("AC", "close-uncommitted.refuses")]
    public void Close_RefusesUncommittedWork_AndDeletesNothing()
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w);
        MakeDirty(worktree);

        var (code, output, error) = StudyWorkspace.Run(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.NotEqual(0, code);
        Assert.Contains("work.txt", output + error, StringComparison.Ordinal);
        Assert.Contains("new.txt", output + error, StringComparison.Ordinal);
        Assert.Contains(Discard, output + error, StringComparison.Ordinal);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(worktree, "work.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(worktree, "new.txt")));
        AssertKept(w, worktree);
    }

    [Fact]
    [Trait("AC", "close-uncommitted.json")]
    public void Close_ListsTheUncommittedFilesInJson()
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w);
        File.WriteAllText(Path.Combine(worktree, "work.txt"), "changed");
        File.Delete(Path.Combine(worktree, "README.md"));
        File.WriteAllText(Path.Combine(worktree, "staged.txt"), "staged");
        new GitRunner(worktree).Run("add", "staged.txt");
        Directory.CreateDirectory(Path.Combine(worktree, "sub"));
        File.WriteAllText(Path.Combine(worktree, "sub", "新 檔.txt"), "new");

        var result = StudyWorkspace.RunJson(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.Equal(3, Code(result));
        var data = result["data"]!;
        Assert.Equal("uncommitted", data["reason"]!.GetValue<string>());
        Assert.Equal(StudyWorkspace.IdOf(worktree), data["id"]!.GetValue<string>());
        Assert.Equal(Branch, data["branch"]!.GetValue<string>());
        Assert.Equal(worktree, data["worktree"]!.GetValue<string>(), ignoreCase: true);
        Assert.Equal(
            [("README.md", "deleted"), ("staged.txt", "added"), ("sub/新 檔.txt", "untracked"), ("work.txt", "modified")],
            Files(result, "uncommitted"));
    }

    [Theory]
    [Trait("AC", "close-uncommitted.discard")]
    [InlineData(Discard, "--json")]
    [InlineData("--json", Discard)]
    public void Close_WithTheDiscardSwitch_RemovesTheTask_AndListsWhatWasDiscarded(string first, string second)
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w);
        MakeDirty(worktree);

        var (code, output, error) = StudyWorkspace.Run(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree), first, second);

        Assert.True(code == 0, output + error);
        Assert.StartsWith("{", output, StringComparison.Ordinal);
        Assert.Equal(DirtyFiles, Files(JsonNode.Parse(output)!.AsObject(), "discarded"));
        AssertRemoved(w, worktree);
        Assert.True(File.Exists(Path.Combine(ArchiveOf(w, worktree), "req.md")));
    }

    [Fact]
    [Trait("AC", "close-uncommitted.discard-keeps-merge-check")]
    public void Close_WithTheDiscardSwitch_StillRefusesUnmergedCommits()
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w, merged: false);
        MakeDirty(worktree);

        var result = StudyWorkspace.RunJson(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree), Discard);

        Assert.Equal(1, Code(result));
        Assert.Contains("device work", Assert.Single(result["data"]!["unmergedCommits"]!.AsArray())!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(worktree, "work.txt")));
        AssertKept(w, worktree);
    }

    [Fact]
    [Trait("AC", "close-uncommitted.ignored")]
    public void Close_IgnoresIgnoredFiles()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("fix", "device");
        w.Repo.Commit(new GitRunner(worktree), "work.txt", "work", "device work");
        var ignore = Path.Combine(worktree, ".gitignore");
        w.Repo.Commit(new GitRunner(worktree), ".gitignore", (File.Exists(ignore) ? File.ReadAllText(ignore) : string.Empty) + "\n*.log\n", "ignore logs");
        w.Repo.Git.Run("checkout", "-q", "develop");
        w.Repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", Branch);
        File.WriteAllText(Path.Combine(worktree, "run.log"), "log");

        var result = StudyWorkspace.RunJson(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.True(Code(result) == 0, Message(result));
        Assert.Empty(Files(result, "discarded"));
        AssertRemoved(w, worktree);
    }

    [Fact]
    [Trait("AC", "close-uncommitted.git-config")]
    public void Close_SeesNewFiles_ThatTheGitConfigHides()
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w);
        File.WriteAllText(Path.Combine(worktree, "new.txt"), "new");
        w.Repo.Git.Run("config", "status.showUntrackedFiles", "no");

        var result = StudyWorkspace.RunJson(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.Equal(3, Code(result));
        Assert.Equal([("new.txt", "untracked")], Files(result, "uncommitted"));
        Assert.True(File.Exists(Path.Combine(worktree, "new.txt")));
        AssertKept(w, worktree);
    }

    [Theory]
    [Trait("AC", "close-uncommitted.unreadable")]
    [InlineData("broken index")]
    [InlineData("no .git file")]
    [InlineData("locked folder")]
    public void Close_RefusesWhenTheStateCannotBeRead(string variant)
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w);
        var folder = Path.Combine(worktree, "locked");
        switch (variant)
        {
            case "broken index":
                File.WriteAllText(IndexOf(worktree), "junk");
                break;
            case "no .git file":
                File.Move(Path.Combine(worktree, ".git"), Path.Combine(w.Repo.Root, "..", "moved.git"));
                break;
            default:
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "new.txt"), "new");
                Access(folder, "/deny", $"{Environment.UserName}:(RD)");
                break;
        }

        try
        {
            var result = StudyWorkspace.RunJson(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

            Assert.Equal(1, Code(result));
            Assert.Equal("status-unreadable", result["data"]!["reason"]!.GetValue<string>());
            var detail = result["data"]!["detail"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(detail));
            Assert.Contains(detail, Message(result), StringComparison.Ordinal);
            AssertKept(w, worktree);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Access(folder, "/remove:d", Environment.UserName);
            }
        }
    }

    /// <summary>Changes who may list <paramref name="folder"/>.</summary>
    private static void Access(string folder, params string[] change)
    {
        using var process = Process.Start(new ProcessStartInfo("icacls", [folder, .. change])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    [Trait("AC", "close-uncommitted.unreadable-with-flag")]
    public void Close_WithTheDiscardSwitch_StillRefusesWhenTheStateCannotBeRead()
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w);
        File.WriteAllText(IndexOf(worktree), "junk");

        var result = StudyWorkspace.RunJson(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree), Discard);

        Assert.Equal(1, Code(result));
        Assert.Equal("status-unreadable", result["data"]!["reason"]!.GetValue<string>());
        AssertKept(w, worktree);
    }

    [Fact]
    [Trait("AC", "close-uncommitted.study")]
    public void Close_DiscardsTheTrialsOfAStudy_AndListsThem()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "review");
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(extra: StudyWorkspace.CloseSummary));
        File.WriteAllText(Path.Combine(worktree, "README.md"), "a changed file");
        File.WriteAllText(Path.Combine(worktree, "trial.txt"), "a trial");

        var result = StudyWorkspace.RunJson(w.Repo.Root, "close", StudyWorkspace.IdOf(worktree));

        Assert.True(Code(result) == 0, Message(result));
        Assert.Equal([("README.md", "modified"), ("trial.txt", "untracked")], Files(result, "discarded"));
        Assert.Contains("trial.txt", Message(result), StringComparison.Ordinal);
        AssertRemoved(w, worktree, "study/review");
    }

    [Theory]
    [Trait("AC", "close-uncommitted.guard")]
    [InlineData("sforge close 20261206-x --discard-uncommitted")]
    [InlineData("& \"C:/x/bin/sforge.exe\" close --discard-uncommitted 20261206-x --json")]
    public void Guard_AsksBeforeUncommittedWorkIsDiscarded(string command)
    {
        var context = new GuardContext(["develop", "main"], "fix/x");

        Assert.Contains("sforge-close-discard", GuardRules.Classify(command, context).Select(f => f.Rule));

        // The cheap pre-check must never skip a class A command.
        Assert.True(GuardRules.MayMatch(command));
        Assert.Empty(GuardRules.Classify("sforge close 20261206-x", context));
    }

    [Fact]
    [Trait("AC", "release-finish.hidden-untracked")]
    public void ReleaseFinish_SeesNewFiles_ThatTheGitConfigHides()
    {
        using var w = new StudyWorkspace();
        var repo = w.Repo;
        repo.Git.Run("tag", "v1.0.0", "main");
        var started = TaskService.Start(new StartOptions(repo.Root, "hotfix", "crash", null, "1.0.1",
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        Assert.True(started.ExitCode == 0, started.Message);
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "20261206-crash");
        repo.Commit(new GitRunner(worktree), "CHANGELOG.md", "# Changelog\n\n## v1.0.1 (2026-12-06)\n\n- No crash\n", "fix: crash");
        var main = repo.Git.Run("rev-parse", "main").Output;
        File.WriteAllText(Path.Combine(worktree, "new.txt"), "new");
        repo.Git.Run("config", "status.showUntrackedFiles", "no");

        var outcome = ReleaseService.Finish(repo.Root, confirmed: true);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("uncommitted", outcome.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(worktree, "new.txt")));
        Assert.Equal(main, repo.Git.Run("rev-parse", "main").Output);
        Assert.Equal(string.Empty, repo.Git.Run("tag", "--list", "v1.0.1").Output);
    }

    [Fact]
    [Trait("AC", "abandon.preview-uncommitted")]
    public void AbandonPreview_ListsUncommittedWork_AndYesStillDeletes()
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w, merged: false);
        MakeDirty(worktree);

        var preview = StudyWorkspace.RunJson(w.Repo.Root, "abandon", StudyWorkspace.IdOf(worktree));

        Assert.Equal(3, Code(preview));
        Assert.Equal(DirtyFiles, Files(preview, "uncommitted"));
        Assert.Contains("work.txt", Message(preview), StringComparison.Ordinal);
        Assert.Contains("new.txt", Message(preview), StringComparison.Ordinal);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(worktree, "work.txt")));
        AssertKept(w, worktree);

        var confirmed = StudyWorkspace.RunJson(w.Repo.Root, "abandon", StudyWorkspace.IdOf(worktree), "--yes");

        Assert.True(Code(confirmed) == 0, Message(confirmed));
        AssertRemoved(w, worktree);
    }

    [Fact]
    [Trait("AC", "abandon.preview-unreadable")]
    public void AbandonPreview_SaysWhenTheStateCannotBeRead()
    {
        using var w = new StudyWorkspace();
        var worktree = Fix(w, merged: false);
        File.WriteAllText(IndexOf(worktree), "junk");

        var preview = StudyWorkspace.RunJson(w.Repo.Root, "abandon", StudyWorkspace.IdOf(worktree));

        Assert.Equal(3, Code(preview));
        var data = preview["data"]!.AsObject();
        Assert.True(data.ContainsKey("uncommitted"), "data.uncommitted is present and null.");
        Assert.Null(data["uncommitted"]);
        var reason = data["statusError"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.Contains(reason, Message(preview), StringComparison.Ordinal);
        AssertKept(w, worktree);
    }
}
