using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary><c>sforge req show</c> and the <c>source:</c> field of Open and Decisions entries (APP-23, APP-25).</summary>
public sealed class ReqShowTests : IDisposable
{
    private readonly MeetingWorkshop _workshop = new();

    public void Dispose() => _workshop.Dispose();

    private string Worktree => _workshop.Worktree;

    /// <summary>Opens a thread with one message from the lead; returns the thread id and the message id.</summary>
    private (string Thread, string Message) ThreadWithOneMessage()
    {
        var thread = _workshop.OpenThread("ui-ux");
        Assert.Equal(ExitCodes.Ok,
            _workshop.Post(MeetingWorkshop.Lead, thread, "ui-ux", MessageKinds.DecisionRequest, "Tabs or one page?", MeetingWorkshop.Now.AddMinutes(1)).ExitCode);
        var message = ThreadStore.Find(Worktree).Store!.Messages(thread).Single().Id;
        return (thread, message);
    }

    /// <summary>Replaces everything after the frontmatter of the req file.</summary>
    private void WriteBody(string body)
    {
        var path = new Workshop(Worktree).ReqPath;
        var text = File.ReadAllText(path).Replace("\r\n", "\n");
        File.WriteAllText(path, text[..(text.IndexOf("## Goal", StringComparison.Ordinal))] + body);
    }

    private static string Body(string decisionSource, string openSource) =>
        $"""
        ## Goal

        Settings in one place.

        ## Decisions

        ### layout
        - decision: One long page.
        - why: Fewer clicks for the operator.
        - by: developer
        - source: {decisionSource}

        ## Acceptance

        ### settings.save
        - level: manual
        - review: no
        - given: The settings page is open.
        - steps:
          1. Change the oven temperature -> the field shows the new value.
          2. Press Save -> the file holds it.

        ## Open

        ### tabs
        - question: Tabs inside the page?
        - options: tabs | one page
        - recommend: one page
        - why: The page is short.
        - after: layout
        - source: {openSource}

        ## Progress

        - [x] 1 Run phase `start`.
        - [ ] 2 Read the code.

        """;

    private static (int Code, JsonNode? Json, string Err) RunJson(string cwd, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run([.. args, "--json"], new StringReader(string.Empty), stdout, stderr, cwd);
        var text = stdout.ToString();
        return (code, text.Length > 0 ? JsonNode.Parse(text) : null, stderr.ToString());
    }

    [Fact]
    [Trait("AC", "req-show.sections")]
    public void ReqShow_PrintsEverySectionOfTheReqFile()
    {
        var (thread, message) = ThreadWithOneMessage();
        var source = $"{thread}#{message}";
        WriteBody(Body(source, source));

        var (code, json, error) = RunJson(Worktree, "req", "show");

        Assert.True(code == ExitCodes.Ok, error);
        var data = json!["data"]!;
        Assert.Equal(new Workshop(Worktree).ReqPath, data["path"]!.GetValue<string>());
        Assert.Equal("20261208-settings", data["frontmatter"]!["id"]!.GetValue<string>());
        Assert.Equal("feat", data["frontmatter"]!["type"]!.GetValue<string>());
        Assert.Equal("spec", data["frontmatter"]!["phase"]!.GetValue<string>());
        Assert.Equal("Settings in one place.", data["goal"]!.GetValue<string>());

        var decision = data["decisions"]!.AsArray().Single()!;
        Assert.Equal("layout", decision["name"]!.GetValue<string>());
        Assert.Equal("One long page.", decision["decision"]!.GetValue<string>());
        Assert.Equal("Fewer clicks for the operator.", decision["why"]!.GetValue<string>());
        Assert.Equal("developer", decision["by"]!.GetValue<string>());
        Assert.Null(decision["evidence"]);
        Assert.Equal(source, decision["source"]!["text"]!.GetValue<string>());
        Assert.Equal(thread, decision["source"]!["thread"]!.GetValue<string>());
        Assert.Equal(message, decision["source"]!["message"]!.GetValue<string>());
        Assert.Null(decision["source"]!["problem"]);
        Assert.Equal("One long page.", decision["fields"]!["decision"]!.GetValue<string>());

        var testCase = data["acceptance"]!.AsArray().Single()!;
        Assert.Equal("settings.save", testCase["id"]!.GetValue<string>());
        Assert.Equal("manual", testCase["level"]!.GetValue<string>());
        Assert.Equal("no", testCase["review"]!.GetValue<string>());
        Assert.Equal("The settings page is open.", testCase["given"]!.GetValue<string>());
        Assert.Equal(
            ["Change the oven temperature -> the field shows the new value.", "Press Save -> the file holds it."],
            testCase["steps"]!.AsArray().Select(s => s!.GetValue<string>()));

        var open = data["open"]!.AsArray().Single()!;
        Assert.Equal("tabs", open["name"]!.GetValue<string>());
        Assert.Equal("Tabs inside the page?", open["question"]!.GetValue<string>());
        Assert.Equal(["tabs", "one page"], open["options"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal("one page", open["recommend"]!.GetValue<string>());
        Assert.Equal("The page is short.", open["why"]!.GetValue<string>());
        Assert.Equal("layout", open["after"]!.GetValue<string>());
        Assert.Equal(message, open["source"]!["message"]!.GetValue<string>());

        var progress = data["progress"]!;
        Assert.Equal(["1", "2"], progress["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        Assert.Equal(["done", "todo"], progress["steps"]!.AsArray().Select(s => s!["status"]!.GetValue<string>()));
        Assert.Equal("2", progress["next"]!.GetValue<string>());
        Assert.Equal(1, progress["closed"]!.GetValue<int>());
        Assert.Equal(2, progress["total"]!.GetValue<int>());
    }

    [Fact]
    [Trait("AC", "req-show.sections")]
    public void ReqShow_WithoutSources_PrintsNullSources()
    {
        WriteBody(Body("x", "x").Replace("- source: x\n", string.Empty));

        var (code, json, error) = RunJson(Worktree, "req", "show");

        Assert.True(code == ExitCodes.Ok, error);
        Assert.Null(json!["data"]!["decisions"]![0]!["source"]);
        Assert.Null(json["data"]!["open"]![0]!["source"]);
    }

    [Fact]
    [Trait("AC", "req-show.outside-workshop")]
    public void ReqShow_OutsideAWorkshop_Fails()
    {
        var (code, json, _) = RunJson(_workshop.Repo.Root, "req", "show");

        Assert.Equal(ExitCodes.Error, code);
        Assert.Contains("not inside a workshop", json!["message"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "req-source.check-spec")]
    public void ReqShow_ReportsABrokenSourceAndStillSucceeds()
    {
        WriteBody(Body("nothing-here", "nothing-here"));

        var (code, json, error) = RunJson(Worktree, "req", "show");

        Assert.True(code == ExitCodes.Ok, error);
        var source = json!["data"]!["decisions"]![0]!["source"]!;
        Assert.Equal("nothing-here", source["text"]!.GetValue<string>());
        Assert.Null(source["thread"]);
        Assert.Contains("<thread id>#<message id>", source["problem"]!.GetValue<string>());
    }

    // The gate itself: every Open entry fails it anyway, so these specs have no Open entry.
    private Outcome CheckSpecWithDecisionSource(string source)
    {
        WriteBody(Body(source, "x")[..Body(source, "x").IndexOf("## Open", StringComparison.Ordinal)] + "## Open\n\n## Progress\n");
        return WorkshopCommands.CheckSpec(Worktree);
    }

    [Fact]
    [Trait("AC", "req-source.check-spec")]
    public void CheckSpec_AcceptsASourceThatNamesAMessageOfTheThread()
    {
        var (thread, message) = ThreadWithOneMessage();

        var outcome = CheckSpecWithDecisionSource($"{thread}#{message}");

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }

    [Fact]
    [Trait("AC", "req-source.check-spec")]
    public void CheckSpec_RejectsASourceOfTheWrongForm()
    {
        ThreadWithOneMessage();

        var outcome = CheckSpecWithDecisionSource("nothing-here");

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Decision 'layout'", outcome.Message);
        Assert.Contains("<thread id>#<message id>", outcome.Message);
    }

    [Fact]
    [Trait("AC", "req-source.check-spec")]
    public void CheckSpec_RejectsASourceWhoseThreadDoesNotExist()
    {
        var (_, message) = ThreadWithOneMessage();

        var outcome = CheckSpecWithDecisionSource($"20261208-0900-gone#{message}");

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Decision 'layout'", outcome.Message);
        Assert.Contains("20261208-0900-gone", outcome.Message);
    }

    [Fact]
    [Trait("AC", "req-source.check-spec")]
    public void CheckSpec_RejectsASourceWhoseMessageIsNotInTheThread()
    {
        var (thread, _) = ThreadWithOneMessage();

        var outcome = CheckSpecWithDecisionSource($"{thread}#20261208020000000-abcdef");

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Decision 'layout'", outcome.Message);
        Assert.Contains("20261208020000000-abcdef", outcome.Message);
    }

    [Fact]
    public void CheckSpec_SkipsAThreadLineThatCannotBeRead()
    {
        // A sender may be in the middle of appending: the half line must not crash the gate.
        var (thread, message) = ThreadWithOneMessage();
        File.AppendAllText(Path.Combine(_workshop.ThreadFolder(thread), "lead.jsonl"), "{\"id\": \"2026120");

        var outcome = CheckSpecWithDecisionSource($"{thread}#{message}");

        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }

    [Fact]
    public void ReqShow_ReportsASourceWhoseThreadIsMissing()
    {
        var (_, message) = ThreadWithOneMessage();
        WriteBody(Body($"20261208-0900-gone#{message}", $"20261208-0900-gone#{message}"));

        var (code, json, error) = RunJson(Worktree, "req", "show");

        Assert.True(code == ExitCodes.Ok, error);
        var source = json!["data"]!["open"]![0]!["source"]!;
        Assert.Equal("20261208-0900-gone", source["thread"]!.GetValue<string>());
        Assert.Contains("20261208-0900-gone", source["problem"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "req-source.check-spec")]
    public void CheckSpec_ChecksTheSourcesOfOpenEntriesToo()
    {
        var (thread, message) = ThreadWithOneMessage();
        WriteBody(Body($"{thread}#{message}", "nothing-here"));

        var outcome = WorkshopCommands.CheckSpec(Worktree);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("Open question 'tabs'", outcome.Message);
        Assert.Contains("<thread id>#<message id>", outcome.Message);
    }
}
