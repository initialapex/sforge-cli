using System.Text.Json.Nodes;
using Sforge.Core.Archive;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>sforge archive list | show</c> (cli-archive-output) and the verification results that close and abandon keep in the
/// archive (archived-evidence). Every command runs through the CLI entry point with <c>--json</c>, as the app runs it.
/// </summary>
public sealed class ArchiveCommandTests : IDisposable
{
    private static readonly TimeSpan Taipei = TimeSpan.FromHours(8);
    private readonly StudyWorkspace _w = new();
    private readonly List<string> _temp = [];

    public void Dispose()
    {
        _w.Dispose();
        foreach (var path in _temp)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException)
            {
                // A leftover temp file is harmless.
            }
        }
    }

    private string Root => _w.Repo.Root;

    private string DefaultArchiveRoot => Path.Combine(Root, ".sforge", "archive");

    private static string ReqText(string id, string title, string type, string phase, string created, string extraBody = "") =>
        $"""
         ---
         sforge-req: 1
         id: {id}
         title: "{title}"
         type: {type}
         phase: {phase}
         branch: {type}/{id[9..]}
         base: develop
         created: {created}
         ---

         ## Goal

         Goal of {id}.

         ## Decisions

         ## Acceptance

         ## Open
         {extraBody}
         ## Progress

         - [x] 1 Start
         - [ ] 2 Write the spec
         """.Replace("\r\n", "\n");

    /// <summary>Writes an archive with TaskArchive.Write from a stand-in worktree that holds only a req file.</summary>
    private void Archive(string id, string title, string type, string phase, string created, ArchiveStatus status, string? reason,
        string? pr, DateTimeOffset closed, string extraBody = "")
    {
        var worktree = Path.Combine(Path.GetTempPath(), "sforge-archive-src-" + Guid.NewGuid().ToString("N")[..8], id);
        _temp.Add(Path.GetDirectoryName(worktree)!);
        Directory.CreateDirectory(Path.Combine(worktree, ".sforge"));
        File.WriteAllText(Path.Combine(worktree, ".sforge", "req.md"), ReqText(id, title, type, phase, created, extraBody));
        var info = new WorkshopInfo(id, title, type, phase, $"{type}/{id[9..]}", worktree, "idle", null, []);
        var outcome = TaskArchive.Write(Root, SforgeConfig.Locate(Root), info, status, reason, pr, closed);
        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }

    private void ArchiveMerged(string id, DateTimeOffset closed) =>
        Archive(id, "Merged " + id, "feat", "pr", "2026-12-01T09:00:00+08:00", ArchiveStatus.Merged, null,
            "https://github.com/o/r/pull/7", closed);

    private static JsonObject Json(string cwd, params string[] args) => StudyWorkspace.RunJson(cwd, args);

    private static int Code(JsonObject result) => result["exitCode"]!.GetValue<int>();

    private static string Message(JsonObject result) => result["message"]?.GetValue<string>() ?? string.Empty;

    private static JsonArray ListData(JsonObject result)
    {
        Assert.True(Code(result) == 0, Message(result));
        return result["data"]!.AsArray();
    }

    private static string? Text(JsonNode? node) => node?.GetValue<string>();

    private static DateTimeOffset At(JsonNode? node) => DateTimeOffset.Parse(node!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);

    private void SetArchiveRoot(string value)
    {
        var path = Path.Combine(Root, ".sforge.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["archiveRoot"] = value;
        File.WriteAllText(path, json.ToJsonString());
    }

    /// <summary>A feat task with two acceptance cases a.one and a.two in its req file; returns the worktree.</summary>
    private string FeatWithCases(string name)
    {
        var worktree = _w.Start("feat", name);
        var req = new Workshop(worktree).ReqPath;
        File.WriteAllText(req, File.ReadAllText(req).Replace("## Acceptance\n",
            "## Acceptance\n\n### a.one\n- level: auto\n- review: no\n\n### a.two\n- level: auto\n- review: no\n\n", StringComparison.Ordinal));
        _w.Repo.Commit(new GitRunner(worktree), "work.txt", "work", "feature work");
        return worktree;
    }

    private static readonly DateTimeOffset RecordedAt = new(2026, 12, 18, 10, 0, 0, Taipei);

    private static void Record(string worktree, string caseId, string result, string? evidence)
    {
        var outcome = VerifyResults.Record(worktree, caseId, result, "verifier", evidence, null, RecordedAt);
        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }

    /// <summary>a.one passes with the evidence folder .sforge/evidence/a.one holding shot.txt; a.two fails with no evidence.</summary>
    private static void RecordWithEvidence(string worktree)
    {
        var folder = Path.Combine(worktree, ".sforge", "evidence", "a.one");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "shot.txt"), "evidence of a.one");
        Record(worktree, "a.one", "PASS", ".sforge/evidence/a.one");
        Record(worktree, "a.two", "FAIL", null);
    }

    private void MergeIntoDevelop(string worktree)
    {
        _w.Repo.Git.Run("checkout", "-q", "develop");
        _w.Repo.Git.Run("merge", "-q", "--no-ff", "-m", "merge", new GitRunner(worktree).Run("rev-parse", "--abbrev-ref", "HEAD").Output.Trim());
    }

    private static JsonObject CaseOf(JsonObject verify, string id) =>
        verify["cases"]!.AsArray().Single(c => Text(c!["id"]) == id)!.AsObject();

    /// <summary>Checks that the archive's verification results are the recorded ones, with a.one's evidence inside the archive.</summary>
    private static void AssertArchivedResults(JsonObject show, string archiveFolder, string head)
    {
        var verify = show["data"]!["verify"]!.AsObject();
        Assert.Equal(head, Text(verify["head"]));

        var one = CaseOf(verify, "a.one")["latest"]!.AsObject();
        Assert.Equal("PASS", Text(one["result"]));
        Assert.Equal("verifier", Text(one["by"]));
        Assert.Equal(head, Text(one["commit"]));
        var evidence = Text(one["evidence"])!;
        Assert.True(Path.IsPathRooted(evidence), $"The evidence path '{evidence}' is not absolute.");
        var full = Path.GetFullPath(evidence);
        Assert.StartsWith(Path.GetFullPath(archiveFolder) + Path.DirectorySeparatorChar, full, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(full), $"The archived evidence {full} does not exist.");
        Assert.Equal("evidence of a.one", File.ReadAllText(Path.Combine(full, "shot.txt")));

        var two = CaseOf(verify, "a.two")["latest"]!.AsObject();
        Assert.Equal("FAIL", Text(two["result"]));
        Assert.Null(two["evidence"]);
    }

    [Fact]
    [Trait("AC", "archive.list-fields")]
    public void List_ReturnsEveryArchiveWithItsFields_NewestClosedFirst()
    {
        // Closed times run against the id order, so a sort by id cannot pass.
        Archive("20261210-zeta", "Merged zeta", "feat", "pr", "2026-12-10T09:00:00+08:00", ArchiveStatus.Merged, null,
            "https://github.com/o/r/pull/7", new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei));
        Archive("20261211-alpha", "Abandoned alpha", "fix", "implement", "2026-12-11T09:00:00+08:00", ArchiveStatus.Abandoned,
            "The approach was wrong.", null, new DateTimeOffset(2026, 12, 13, 9, 0, 0, Taipei));
        Archive("20261212-mid", "Reported study", "study", "report", "2026-12-12T09:00:00+08:00", ArchiveStatus.Reported, null, null,
            new DateTimeOffset(2026, 12, 12, 9, 0, 0, Taipei));

        var list = ListData(Json(Root, "archive", "list"));

        Assert.Equal(["20261211-alpha", "20261212-mid", "20261210-zeta"], list.Select(e => Text(e!["id"])));

        var abandoned = list[0]!.AsObject();
        Assert.Equal("Abandoned alpha", Text(abandoned["title"]));
        Assert.Equal("fix", Text(abandoned["type"]));
        Assert.Equal("abandoned", Text(abandoned["status"]));
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei), At(abandoned["started"]));
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 9, 0, 0, Taipei), At(abandoned["closed"]));
        Assert.Null(abandoned["pr"]);
        Assert.Equal("The approach was wrong.", Text(abandoned["reason"]));
        Assert.Equal("fix/alpha", Text(abandoned["branch"]));

        var study = list[1]!.AsObject();
        Assert.Equal("reported", Text(study["status"]));
        Assert.Equal("study", Text(study["type"]));

        var merged = list[2]!.AsObject();
        Assert.Equal("merged", Text(merged["status"]));
        Assert.Equal("https://github.com/o/r/pull/7", Text(merged["pr"]));
        Assert.Null(merged["reason"]);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei), At(merged["closed"]));
    }

    [Fact]
    [Trait("AC", "archive.list-empty")]
    public void List_WithoutAnArchive_IsEmpty()
    {
        Assert.False(Directory.Exists(DefaultArchiveRoot), "The fixture has no archive yet.");

        var list = ListData(Json(Root, "archive", "list"));

        Assert.Empty(list);
    }

    [Fact]
    [Trait("AC", "archive.list-skips-broken")]
    public void List_SkipsAFolderWithoutWorkspaceMd()
    {
        ArchiveMerged("20261210-whole", new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei));
        var broken = Path.Combine(DefaultArchiveRoot, "20261212-half");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "req.md"), ReqText("20261212-half", "Half", "feat", "pr", "2026-12-12T09:00:00+08:00"));

        var list = ListData(Json(Root, "archive", "list"));

        Assert.Equal(["20261210-whole"], list.Select(e => Text(e!["id"])));
    }

    [Fact]
    [Trait("AC", "archive.list-from-worktree")]
    public void List_InsideATaskWorktree_ReadsTheMainCheckoutsArchive()
    {
        ArchiveMerged("20261210-whole", new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei));
        var worktree = _w.Start("feat", "other");

        var list = ListData(Json(worktree, "archive", "list"));

        Assert.Equal(["20261210-whole"], list.Select(e => Text(e!["id"])));
    }

    [Fact]
    [Trait("AC", "archive.custom-root")]
    public void ListAndShow_ReadTheArchiveRootOfSforgeJson()
    {
        var custom = Path.Combine(Path.GetTempPath(), "sforge-archive-root-" + Guid.NewGuid().ToString("N")[..8]);
        _temp.Add(custom);
        // .sforge.json is on develop: the setup commit is merged there.
        _w.Repo.Git.Run("checkout", "-q", "develop");
        SetArchiveRoot(custom);
        ArchiveMerged("20261210-moved", new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei));
        Assert.True(Directory.Exists(Path.Combine(custom, "20261210-moved")), "The fixture archive is in the custom root.");

        var list = ListData(Json(Root, "archive", "list"));
        var show = Json(Root, "archive", "show", "20261210-moved");

        Assert.Equal(["20261210-moved"], list.Select(e => Text(e!["id"])));
        Assert.True(Code(show) == 0, Message(show));
        Assert.Equal("20261210-moved", Text(show["data"]!["workspace"]!["id"]));
        Assert.Equal(Path.GetFullPath(Path.Combine(custom, "20261210-moved", "req.md")),
            Path.GetFullPath(Text(show["data"]!["req"]!["path"])!), ignoreCase: true);
    }

    [Fact]
    [Trait("AC", "archive.show-old")]
    public void Show_AnArchiveWithoutVerifyJson_ReturnsWorkspaceReqAndNullVerify()
    {
        const string open = "\n### keep-or-drop\n- question: Keep the old parser?\n- options: keep | drop\n- recommend: drop\n- why: It is unused.\n\n";
        Archive("20261211-stopped", "Stopped task", "fix", "implement", "2026-12-11T09:00:00+08:00", ArchiveStatus.Abandoned,
            "Out of time.", null, new DateTimeOffset(2026, 12, 13, 9, 0, 0, Taipei), open);

        var show = Json(Root, "archive", "show", "20261211-stopped");

        Assert.True(Code(show) == 0, Message(show));
        var data = show["data"]!.AsObject();

        var workspace = data["workspace"]!.AsObject();
        Assert.Equal("20261211-stopped", Text(workspace["id"]));
        Assert.Equal("Stopped task", Text(workspace["title"]));
        Assert.Equal("fix", Text(workspace["type"]));
        Assert.Equal("abandoned", Text(workspace["status"]));
        Assert.Equal("Out of time.", Text(workspace["reason"]));
        Assert.Null(workspace["pr"]);
        Assert.Equal("fix/stopped", Text(workspace["branch"]));
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei), At(workspace["started"]));
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 9, 0, 0, Taipei), At(workspace["closed"]));

        var req = data["req"]!.AsObject();
        Assert.Equal(Path.GetFullPath(Path.Combine(DefaultArchiveRoot, "20261211-stopped", "req.md")),
            Path.GetFullPath(Text(req["path"])!), ignoreCase: true);
        Assert.Equal("implement", Text(req["frontmatter"]!["phase"]));
        Assert.Equal("Goal of 20261211-stopped.", Text(req["goal"]));
        var entry = Assert.Single(req["open"]!.AsArray())!.AsObject();
        Assert.Equal("keep-or-drop", Text(entry["name"]));
        Assert.Equal(["keep", "drop"], entry["options"]!.AsArray().Select(Text));
        Assert.Equal(2, req["progress"]!["total"]!.GetValue<int>());
        Assert.Equal("2", Text(req["progress"]!["next"]));

        Assert.True(data.ContainsKey("verify"), "data has no verify key.");
        Assert.Null(data["verify"]);
    }

    [Fact]
    [Trait("AC", "archive.show-unknown")]
    public void Show_AnUnknownId_FailsWithAMessage()
    {
        ArchiveMerged("20261210-whole", new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei));

        var show = Json(Root, "archive", "show", "20990101-nothing");

        Assert.Equal(1, Code(show));
        Assert.Contains("20990101-nothing", Message(show), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "archive.show-unknown")]
    public void Show_AnIdThatLeavesTheArchiveRoot_Fails()
    {
        ArchiveMerged("20261210-whole", new DateTimeOffset(2026, 12, 11, 9, 0, 0, Taipei));
        // A workspace.md one level above the archive root must not be read as an archive.
        File.Copy(Path.Combine(DefaultArchiveRoot, "20261210-whole", "workspace.md"), Path.Combine(Root, ".sforge", "workspace.md"));
        File.Copy(Path.Combine(DefaultArchiveRoot, "20261210-whole", "req.md"), Path.Combine(Root, ".sforge", "req.md"));

        Assert.Equal(1, Code(Json(Root, "archive", "show", "..")));
        Assert.Equal(1, Code(Json(Root, "archive", "show", "../archive/20261210-whole")));
    }

    [Fact]
    [Trait("AC", "archive.show-unknown")]
    public void Archive_WithoutASubcommand_IsAUsageError()
    {
        var (code, _, error) = StudyWorkspace.Run(Root, "archive");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("archive list", error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "archive.close-evidence")]
    public void Close_KeepsTheVerificationResultsAndTheirEvidence()
    {
        var worktree = FeatWithCases("closing");
        RecordWithEvidence(worktree);
        var head = new GitRunner(worktree).Run("rev-parse", "HEAD").Output.Trim();
        var id = StudyWorkspace.IdOf(worktree);
        MergeIntoDevelop(worktree);

        var close = StudyWorkspace.Run(Root, "close", id);
        Assert.True(close.Code == 0, close.Out + close.Err);

        var archive = Path.Combine(DefaultArchiveRoot, id);
        Assert.True(File.Exists(Path.Combine(archive, "verify.json")), "The archive holds no verify.json.");
        Assert.Equal("evidence of a.one", File.ReadAllText(Path.Combine(archive, "evidence", "a.one", "shot.txt")));

        var show = Json(Root, "archive", "show", id);
        Assert.True(Code(show) == 0, Message(show));
        Assert.Equal("merged", Text(show["data"]!["workspace"]!["status"]));
        AssertArchivedResults(show, archive, head);
    }

    [Fact]
    [Trait("AC", "archive.abandon-evidence")]
    public void Abandon_WithAReason_KeepsTheVerificationResultsAndTheirEvidence()
    {
        var worktree = FeatWithCases("dropping");
        RecordWithEvidence(worktree);
        var head = new GitRunner(worktree).Run("rev-parse", "HEAD").Output.Trim();
        var id = StudyWorkspace.IdOf(worktree);

        var abandon = StudyWorkspace.Run(Root, "abandon", id, "--reason", "dropped", "--yes");
        Assert.True(abandon.Code == 0, abandon.Out + abandon.Err);

        var archive = Path.Combine(DefaultArchiveRoot, id);
        Assert.True(File.Exists(Path.Combine(archive, "verify.json")), "The archive holds no verify.json.");
        var show = Json(Root, "archive", "show", id);
        Assert.True(Code(show) == 0, Message(show));
        Assert.Equal("abandoned", Text(show["data"]!["workspace"]!["status"]));
        Assert.Equal("dropped", Text(show["data"]!["workspace"]!["reason"]));
        AssertArchivedResults(show, archive, head);
    }

    [Fact]
    [Trait("AC", "archive.evidence-not-copied")]
    public void Close_LeavesEvidenceOutsideTheWorktreeOrMissing_AsItsOriginalText()
    {
        var outside = Path.Combine(Path.GetTempPath(), "sforge-outside-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        _temp.Add(outside);
        File.WriteAllText(outside, "outside evidence");
        var worktree = FeatWithCases("outside");
        Record(worktree, "a.one", "PASS", outside);
        Record(worktree, "a.two", "PASS", ".sforge/evidence/missing.txt");
        var id = StudyWorkspace.IdOf(worktree);
        MergeIntoDevelop(worktree);

        var close = StudyWorkspace.Run(Root, "close", id);
        Assert.True(close.Code == 0, close.Out + close.Err);

        var show = Json(Root, "archive", "show", id);
        Assert.True(Code(show) == 0, Message(show));
        var verify = show["data"]!["verify"]!.AsObject();
        Assert.Equal(outside, Text(CaseOf(verify, "a.one")["latest"]!["evidence"]));
        Assert.Equal(".sforge/evidence/missing.txt", Text(CaseOf(verify, "a.two")["latest"]!["evidence"]));
        var archive = Path.Combine(DefaultArchiveRoot, id);
        Assert.DoesNotContain(Directory.EnumerateFiles(archive, "*", SearchOption.AllDirectories),
            f => File.ReadAllText(f).Contains("outside evidence", StringComparison.Ordinal));
    }
}
