using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// A throwaway repository set up with sforge, with a fixture plugin whose study playbook has the fixed steps
/// start (a shared phase with two steps), Goal, plan, work, report, Q&amp;A, close; the work step is step 4.
/// Commands run through the CLI entry point.
/// </summary>
public sealed class StudyWorkspace : IDisposable
{
    public const string StudyPlaybook =
        """
        # Playbook: study

        1. Run phase `start` (skip when resuming).
        2. Write Goal in your own words.
        3. Phase `plan`: list your own steps with `sforge progress add`.
        4. Phase `work`: work your steps one by one.
        5. Phase `report`: write the report from the template.
        6. Answer the developer's questions in the Q&A section.
        7. Write the close summary, then run phase `close`.
        """;

    public const string FeatPlaybook =
        """
        # Playbook: feat

        1. Run phase `start` (skip when resuming).
        2. Read the code.
        3. Write the spec.
        """;

    public const string StartPhase =
        """
        # Phase: start

        1. Start the workshop.
        2. Write Goal.
        """;

    /// <summary>The step ids the fixture study playbook gives Progress.</summary>
    public static readonly string[] StudyStepIds = ["1", "1.1", "1.2", "2", "3", "4", "5", "6", "7"];

    public TempRepo Repo { get; }

    public string Plugin { get; }

    public StudyWorkspace()
    {
        Repo = new TempRepo();
        Repo.SetUpSforge();
        Plugin = Path.Combine(Path.GetDirectoryName(Repo.Root)!, "plugin");
        var forge = Path.Combine(Plugin, "skills", "forge");
        Directory.CreateDirectory(Path.Combine(forge, "playbooks"));
        Directory.CreateDirectory(Path.Combine(forge, "phases"));
        File.WriteAllText(Path.Combine(forge, "playbooks", "study.md"), StudyPlaybook);
        File.WriteAllText(Path.Combine(forge, "playbooks", "feat.md"), FeatPlaybook);
        File.WriteAllText(Path.Combine(forge, "phases", "start.md"), StartPhase);
    }

    public static (int Code, string Out, string Err) Run(string cwd, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run(args, new StringReader(string.Empty), stdout, stderr, cwd);
        return (code, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Runs with <c>--json</c> and returns the whole payload (exitCode, message, data).</summary>
    public static JsonObject RunJson(string cwd, params string[] args)
    {
        var (_, output, error) = Run(cwd, [.. args, "--json"]);
        Assert.True(output.Trim().Length > 0, $"No JSON output. stderr: {error}");
        return JsonNode.Parse(output)!.AsObject();
    }

    /// <summary>Starts a workshop with the fixture plugin and returns its worktree; fails the test when the start fails.</summary>
    public string Start(string type, string name, params string[] extra)
    {
        var result = RunJson(Repo.Root, ["start", "--type", type, "--name", name, "--plugin", Plugin, .. extra]);
        Assert.True(result["exitCode"]!.GetValue<int>() == 0, result["message"]?.GetValue<string>());
        return result["data"]!["worktree"]!.GetValue<string>();
    }

    public static string IdOf(string worktree) => Path.GetFileName(worktree);

    public static ReqFile Req(string worktree) => ReqFile.Load(new Workshop(worktree).ReqPath);

    public static List<ProgressStep> Steps(string worktree) =>
        ProgressList.Parse(ReqDocument.Section(Req(worktree).Body, "Progress")?.Text ?? string.Empty);

    public static string ReportPath(string worktree) => Path.Combine(worktree, ".sforge", "report.html");

    /// <summary>Marks every step before the report step (5) done, with one work sub-step added and done.</summary>
    public static void CloseStepsBeforeReport(string worktree)
    {
        Assert.Equal(0, Run(worktree, "progress", "add", "Read the parser").Code);
        foreach (var id in new[] { "1", "1.1", "1.2", "2", "3", "4", "4.1" })
        {
            Assert.Equal(0, Run(worktree, "progress", "set", id, "done").Code);
        }
    }

    public const string GoodFinding =
        """
        <article class="finding" data-finding="F1" data-severity="high">
          <h3>Retries a removed device</h3>
          <div class="body">
            <div class="evidence" data-evidence="file"><a href="src/Port.cs" data-file="src/Port.cs" data-line="118">src/Port.cs:118</a></div>
          </div>
        </article>
        """;

    public const string SecondFinding =
        """
        <article class="finding" data-finding="F2" data-severity="info">
          <h3>The log has no retry delay</h3>
          <div class="evidence" data-evidence="command"><code>dotnet test</code><pre>Passed: 1</pre></div>
        </article>
        """;

    public const string GoodSummary = """<section id="summary" data-summary><h2>Summary</h2><p>The retry logic is sound except F1.</p></section>""";

    public const string CloseSummary =
        """<section id="closing" data-close-summary><h2>結案總結</h2><h3>問答釐清了什麼</h3><p>無</p></section>""";

    /// <summary>A report in the template's form: a kind, a summary, and the findings, plus any extra sections.</summary>
    public static string Report(string kind = """data-report-kind="review" """, string summary = GoodSummary,
        string findings = GoodFinding + SecondFinding, string extra = "") =>
        $"""
        <!DOCTYPE html>
        <html lang="zh-Hant">
        <head><meta charset="utf-8"><title>Review</title></head>
        <body>
        <div class="kind" {kind}>review</div>
        {summary}
        <section id="findings">
        {findings}
        </section>
        {extra}
        </body>
        </html>
        """;

    public static void WriteReport(string worktree, string html) => File.WriteAllText(ReportPath(worktree), html);

    public void Dispose() => Repo.Dispose();
}
