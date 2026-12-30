using System.Text.Json.Nodes;
using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>sforge verify carry</c>: a pass of an unaffected agent or manual case also covers a later HEAD, and every output
/// tells it from a check at HEAD. In this workshop three cases pass at commit A, then HEAD moves to B.
/// </summary>
public abstract class VerifyCarryWorkshop : IDisposable
{
    protected const string Agent = "panel.screen";
    protected const string Manual = "panel.led";
    protected const string Auto = "panel.rows";
    protected const string Reason = "The diff only touches the export";
    protected const int Stale = 4;
    protected static readonly DateTimeOffset VerifiedAt = new(2026, 12, 6, 9, 30, 0, TimeSpan.FromHours(8));

    private readonly StudyWorkspace _w = new();
    private readonly string _worktree;
    private readonly GitRunner _git;
    private readonly string _a;
    private readonly string _b;

    protected VerifyCarryWorkshop()
    {
        _worktree = _w.Start("feat", "panel");
        _git = new GitRunner(_worktree);
        EditReq("## Acceptance\n",
            $"## Acceptance\n\n### {Agent}\n- level: agent\n- steps:\n  1. a -> b\n\n### {Manual}\n- level: manual\n- steps:\n  1. a -> b\n\n### {Auto}\n- level: auto\n- steps:\n  1. a -> b\n\n");
        _a = Commit("a.txt");
        RecordAt(Agent, "PASS+NOTES", "verifier", "2 px off");
        RecordAt(Manual, "PASS", "developer");
        RecordAt(Auto, "PASS", "verifier");
        _b = Commit("b.txt");
    }

    public void Dispose()
    {
        _w.Dispose();
        GC.SuppressFinalize(this);
    }

    protected string Root => _w.Repo.Root;

    protected string Worktree => _worktree;

    protected GitRunner Git => _git;

    protected string A => _a;

    protected string B => _b;

    protected string ResultsFile => VerifyResults.PathFor(new Workshop(_worktree));

    protected void EditReq(string old, string replacement)
    {
        var path = new Workshop(_worktree).ReqPath;
        var text = File.ReadAllText(path);
        Assert.Contains(old, text);
        File.WriteAllText(path, text.Replace(old, replacement));
    }

    protected string Commit(string file)
    {
        _w.Repo.Commit(_git, file, file, "feat: " + file);
        return _git.Run("rev-parse", "HEAD").Output;
    }

    protected void RecordAt(string id, string result, string by, string? note = null)
    {
        var outcome = VerifyResults.Record(_worktree, id, result, by, ".sforge/evidence/" + id, note, VerifiedAt);
        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }

    /// <summary>Records a result now, so it is newer than a carried one.</summary>
    protected void RecordNow(string id, string result, string by) =>
        Assert.Equal(0, StudyWorkspace.Run(_worktree, "verify", "record", id, result, "--by", by, "--note", "n").Code);

    protected (int Code, string Text) Sforge(params string[] args)
    {
        var (code, output, error) = StudyWorkspace.Run(_worktree, args);
        return (code, output + error);
    }

    protected (int Code, string Text) Carry(string id, string from, params string[] more) =>
        Sforge(["verify", "carry", id, "--from", from, "--reason", Reason, .. more]);

    protected void MustCarry(string id, string from, params string[] more)
    {
        var (code, text) = Carry(id, from, more);
        Assert.True(code == 0, text);
    }

    /// <summary>Runs a carry that must be refused with exit code 1 and leave the file as it is; returns its message.</summary>
    protected string Refused(params string[] args)
    {
        var before = File.ReadAllText(ResultsFile);
        var (code, text) = Sforge(["verify", "carry", .. args]);
        Assert.True(code == ExitCodes.Error, $"'{string.Join(' ', args)}' gave exit code {code}: {text}");
        Assert.Equal(before, File.ReadAllText(ResultsFile));
        return text;
    }

    protected JsonNode List() => StudyWorkspace.RunJson(_worktree, "verify", "list")["data"]!;

    protected static JsonNode CaseOf(JsonNode view, string id) => view["cases"]!.AsArray().Single(c => c!["id"]!.GetValue<string>() == id)!;

    protected JsonObject[] Stored(string id) =>
        [.. JsonNode.Parse(File.ReadAllText(ResultsFile))!["results"]!.AsArray().OfType<JsonObject>().Where(r => r["case"]!.GetValue<string>() == id)];

    protected static string? Text(JsonNode? node) => node?.GetValue<string>();

    protected static DateTimeOffset At(JsonNode? node) => node!.GetValue<DateTimeOffset>();
}
