using System.Text.Json.Nodes;
using Sforge.Core.Archive;
using Sforge.Core.Config;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// The optional Design section of the req file: class and sequence diagrams as Mermaid blocks. Every command runs
/// through the CLI entry point with <c>--json</c>, as the app runs it.
/// </summary>
public sealed class ReqDesignTests : IDisposable
{
    private readonly StudyWorkspace _w = new();
    private readonly List<string> _temp = [];

    public void Dispose()
    {
        _w.Dispose();
        foreach (var path in _temp.Where(Directory.Exists))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private const string ClassMermaid = "classDiagram\n    class Parser {\n        <<changed>>\n        +Parse(text) Tree\n    }\n    Parser ..> Tree : creates";

    private const string BeforeMermaid = "sequenceDiagram\n    App->>Parser: Parse\n    Parser-->>App: text";

    private const string AfterMermaid = "sequenceDiagram\n    App->>Parser: Parse\n    Note over Parser: new: build a tree\n    Parser-->>App: tree";

    private static string Fence(string mermaid) => "```mermaid\n" + mermaid + "\n```\n";

    /// <summary>A class diagram, a before and after pair, and a none entry, in this order.</summary>
    private static readonly string FourEntries =
        "### parser-classes\n- kind: class\n- title: What changes in the parser\n- why: Only Parser changes.\n\n" + Fence(ClassMermaid) +
        "\n### parse-before\n- kind: sequence\n- title: Parse, before\n- flow: parse\n- state: before\n- why: The app gets plain text.\n\n" + Fence(BeforeMermaid) +
        "\n### parse-after\n- kind: sequence\n- title: Parse, after\n- flow: parse\n- state: after\n- why: The app gets a tree.\n\n" + Fence(AfterMermaid) +
        "\n### storage\n- kind: none\n- title: No storage diagram\n- why: Storage is not touched.\n";

    /// <summary>A req body that passes the spec gate; null <paramref name="design"/> leaves the section out.</summary>
    private static string Body(string? design) =>
        "## Goal\n\nParse the text into a tree.\n\n" +
        "## Decisions\n\n### output\n- decision: The parser returns a tree.\n- why: The app needs the structure.\n- by: developer\n\n" +
        (design is null ? string.Empty : "## Design\n\n" + design + "\n") +
        "## Acceptance\n\n### parser.tree\n- level: auto\n- review: no\n- given: A text.\n- steps:\n  1. Parse it -> a tree.\n\n" +
        "## Open\n\n" +
        "## Progress\n\n- [ ] 1 Read the code.\n- [ ] 2 Write the spec.\n";

    /// <summary>Starts a feat workshop and replaces everything after the frontmatter of its req file.</summary>
    private string WorkshopWith(string? design, string newLine = "\n")
    {
        var worktree = _w.Start("feat", "parser");
        var path = new Workshop(worktree).ReqPath;
        var text = File.ReadAllText(path).Replace("\r\n", "\n");
        text = text[..text.IndexOf("## Goal", StringComparison.Ordinal)] + Body(design);
        File.WriteAllText(path, text.Replace("\n", newLine));
        return worktree;
    }

    private static JsonObject Show(string worktree)
    {
        var result = StudyWorkspace.RunJson(worktree, "req", "show");
        Assert.True(result["exitCode"]!.GetValue<int>() == ExitCodes.Ok, Text(result["message"]));
        return result["data"]!.AsObject();
    }

    private static JsonArray DesignOf(JsonObject req)
    {
        Assert.True(req["design"] is JsonArray, "The req view has no design list.");
        return req["design"]!.AsArray();
    }

    private static string? Text(JsonNode? node) => node?.GetValue<string>();

    private static IEnumerable<string?> Names(JsonArray design) => design.Select(d => Text(d!["name"]));

    private static (int Code, List<string> Problems) CheckSpec(string worktree)
    {
        var result = StudyWorkspace.RunJson(worktree, "check", "spec");
        return (result["exitCode"]!.GetValue<int>(), result["data"]!["problems"]!.AsArray().Select(p => Text(p)!).ToList());
    }

    private static void AssertPasses(string worktree)
    {
        var (code, problems) = CheckSpec(worktree);
        Assert.Empty(problems);
        Assert.Equal(ExitCodes.Ok, code);
    }

    [Fact]
    [Trait("AC", "req-design.show")]
    public void ReqShow_ListsTheDiagramsInFileOrder()
    {
        var design = DesignOf(Show(WorkshopWith(FourEntries)));

        Assert.Equal(["parser-classes", "parse-before", "parse-after", "storage"], Names(design));
        Assert.Equal(["class", "sequence", "sequence", "none"], design.Select(d => Text(d!["kind"])));
        Assert.Equal(["What changes in the parser", "Parse, before", "Parse, after", "No storage diagram"], design.Select(d => Text(d!["title"])));
        Assert.Equal(["Only Parser changes.", "The app gets plain text.", "The app gets a tree.", "Storage is not touched."],
            design.Select(d => Text(d!["why"])));
        Assert.Equal([null, "parse", "parse", null], design.Select(d => Text(d!["flow"])));
        Assert.Equal([null, "before", "after", null], design.Select(d => Text(d!["state"])));
        Assert.Equal([ClassMermaid, BeforeMermaid, AfterMermaid, null], design.Select(d => Text(d!["mermaid"])));
    }

    [Fact]
    [Trait("AC", "req-design.show")]
    public void ReqShow_KeepsTheMermaidOutOfTheFields()
    {
        var design = DesignOf(Show(WorkshopWith(FourEntries)));

        var fields = design[0]!["fields"]!.AsObject();
        Assert.Equal(["kind", "title", "why"], fields.Select(f => f.Key));
        Assert.Equal("Only Parser changes.", Text(fields["why"]));
        Assert.Equal(["kind", "title", "flow", "state", "why"], design[1]!["fields"]!.AsObject().Select(f => f.Key));
    }

    [Fact]
    [Trait("AC", "req-design.show-broken")]
    public void ReqShow_ShowsEntriesWithErrorsAsTheyAre()
    {
        var worktree = WorkshopWith(
            "### states\n- kind: state\n- title: States\n\n" + Fence("stateDiagram-v2\n    A --> B") +
            "\n### no-diagram\n- kind: class\n- title: Forgotten\n" +
            "\n### two-diagrams\n- kind: class\n- title: Two\n\n" + Fence("classDiagram\n    class First") + "\n" + Fence("classDiagram\n    class Second") +
            "\n### to-review\n- kind: class\n- title: Look here\n- review: needed\n- review-why: It changes a public interface.\n\n" + Fence(ClassMermaid));

        var design = DesignOf(Show(worktree));

        Assert.Equal(["states", "no-diagram", "two-diagrams", "to-review"], Names(design));
        Assert.Equal("state", Text(design[0]!["kind"]));
        Assert.Equal("stateDiagram-v2\n    A --> B", Text(design[0]!["mermaid"]));
        Assert.Null(design[0]!["why"]);
        Assert.Null(design[1]!["mermaid"]);
        Assert.Equal("classDiagram\n    class First", Text(design[2]!["mermaid"]));
        Assert.Equal("needed", Text(design[3]!["fields"]!["review"]));
        Assert.Equal("It changes a public interface.", Text(design[3]!["fields"]!["review-why"]));
    }

    /// <summary>Lines that outside a fence are a section, an entry, fields, continuation lines, or a comment.</summary>
    private const string TrickyMermaid =
        "classDiagram\n" +
        "    class IStore {\n" +
        "        <<interface, new>>\n" +
        "\n" +
        "      +Save(item) bool\n" +
        "    }\n" +
        "## Open\n" +
        "### not-an-entry\n" +
        "- kind: none\n" +
        "  a continuation line\n" +
        "%% a Mermaid comment\n" +
        "<!-- an HTML comment -->\n" +
        "    Store <|-- FileStore  \n" +
        "\tApp --> Store\n" +
        "\n" +
        "    App ..> Store : <!-- not closed";

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [Trait("AC", "req-design.verbatim")]
    public void ReqShow_KeepsTheMermaidVerbatim(string newLine)
    {
        var req = Show(WorkshopWith(
            "### store\n- kind: class\n- title: The store\n- why: The store is new.\n\n" + Fence(TrickyMermaid) +
            "\n### after-it\n- kind: none\n- why: The entry after the fence.\n", newLine));

        var design = DesignOf(req);
        Assert.Equal(["store", "after-it"], Names(design));
        Assert.Equal(TrickyMermaid, Text(design[0]!["mermaid"]));
        Assert.Equal("class", Text(design[0]!["kind"]));
        Assert.Equal("The store is new.", Text(design[0]!["why"]));
        Assert.Equal("The entry after the fence.", Text(design[1]!["why"]));

        Assert.Equal("parser.tree", Text(Assert.Single(req["acceptance"]!.AsArray())!["id"]));
        Assert.Empty(req["open"]!.AsArray());
        Assert.Equal(2, req["progress"]!["total"]!.GetValue<int>());
    }

    [Fact]
    [Trait("AC", "req-design.commented-out")]
    public void ReqShow_LeavesOutAnExampleInAComment()
    {
        var design = DesignOf(Show(WorkshopWith(
            "<!-- Example:\n### example\n- kind: class\n\n" + Fence("classDiagram\n    class Example") + "-->\n\n" +
            "### real\n- kind: class\n- title: Real\n\n" + Fence(ClassMermaid))));

        Assert.Equal(["real"], Names(design));
        Assert.Equal(ClassMermaid, Text(design[0]!["mermaid"]));
    }

    [Fact]
    [Trait("AC", "req-design.commented-out")]
    public void ReqShow_AFenceWithoutAnEndHidesNothingAfterIt()
    {
        var req = Show(WorkshopWith(
            "### unclosed\n- kind: class\n- title: Unclosed\n\n```mermaid\nclassDiagram\n    class Lost\n\n" +
            "### complete\n- kind: class\n- title: Complete\n\n" + Fence(ClassMermaid)));

        var design = DesignOf(req);
        Assert.Equal(["unclosed", "complete"], Names(design));
        Assert.Null(design[0]!["mermaid"]);
        Assert.Equal(ClassMermaid, Text(design[1]!["mermaid"]));
        Assert.Equal("parser.tree", Text(Assert.Single(req["acceptance"]!.AsArray())!["id"]));
    }

    [Fact]
    [Trait("AC", "req-design.absent")]
    public void AReqFileWithoutDesign_ShowsAnEmptyListAndPassesTheGate()
    {
        var worktree = WorkshopWith(design: null);

        Assert.Empty(DesignOf(Show(worktree)));
        AssertPasses(worktree);
    }

    /// <summary>Archives a stand-in worktree that holds only a req file.</summary>
    private void Archive(string id, string? design)
    {
        var worktree = Path.Combine(Path.GetTempPath(), "sforge-design-src-" + Guid.NewGuid().ToString("N")[..8], id);
        _temp.Add(Path.GetDirectoryName(worktree)!);
        Directory.CreateDirectory(Path.Combine(worktree, ".sforge"));
        File.WriteAllText(Path.Combine(worktree, ".sforge", "req.md"),
            $"---\nsforge-req: 1\nid: {id}\ntitle: \"Parser\"\ntype: feat\nphase: pr\nbranch: feat/parser\nbase: develop\ncreated: 2027-01-02T09:00:00+08:00\n---\n\n" + Body(design));
        var info = new WorkshopInfo(id, "Parser", "feat", "pr", "feat/parser", worktree, "idle", null, []);
        var outcome = TaskArchive.Write(_w.Repo.Root, SforgeConfig.Locate(_w.Repo.Root), info, ArchiveStatus.Merged, null,
            "https://github.com/o/r/pull/7", new DateTimeOffset(2027, 1, 3, 9, 0, 0, TimeSpan.FromHours(8)));
        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }

    private JsonArray ArchivedDesign(string id)
    {
        var show = StudyWorkspace.RunJson(_w.Repo.Root, "archive", "show", id);
        Assert.True(show["exitCode"]!.GetValue<int>() == ExitCodes.Ok, Text(show["message"]));
        return DesignOf(show["data"]!["req"]!.AsObject());
    }

    [Fact]
    [Trait("AC", "req-design.archive-show")]
    public void ArchiveShow_HasTheDiagrams()
    {
        Archive("20270102-with-design", FourEntries);
        Archive("20270102-without-design", design: null);

        var design = ArchivedDesign("20270102-with-design");

        Assert.Equal(["parser-classes", "parse-before", "parse-after", "storage"], Names(design));
        Assert.Equal([ClassMermaid, BeforeMermaid, AfterMermaid, null], design.Select(d => Text(d!["mermaid"])));
        Assert.Empty(ArchivedDesign("20270102-without-design"));
    }

    [Fact]
    [Trait("AC", "req-design.check-passes")]
    public void CheckSpec_AcceptsEveryKind() =>
        AssertPasses(WorkshopWith(FourEntries +
            "\n### export-after\n- kind: sequence\n- title: Export\n- flow: export\n- state: after\n- why: A new flow.\n\n" + Fence(AfterMermaid)));

    [Fact]
    [Trait("AC", "req-design.check-passes")]
    public void CheckSpec_AcceptsAMissingTitleAndABeforeWithoutAnAfter() =>
        AssertPasses(WorkshopWith("### parse-before\n- kind: sequence\n- flow: parse\n- state: before\n\n" + Fence(BeforeMermaid)));

    private const string Block = "\n```mermaid\nclassDiagram\n    class A\n```\n";

    [Theory]
    [InlineData("### broken\n- title: No kind\n" + Block, new[] { "'broken'", "class", "sequence", "none" })]
    [InlineData("### broken\n- kind: state\n" + Block, new[] { "'broken'", "class", "sequence", "none" })]
    [InlineData("### broken\n- kind: class\n- title: No block\n", new[] { "'broken'", "mermaid" })]
    [InlineData("### broken\n- kind: sequence\n- title: No block\n", new[] { "'broken'", "mermaid" })]
    [InlineData("### broken\n- kind: class\n\n```mermaid\n   \n\n```\n", new[] { "'broken'", "mermaid" })]
    [InlineData("### broken\n- kind: class\n\n```text\nclassDiagram\n```\n", new[] { "'broken'", "mermaid" })]
    [InlineData("### broken\n- kind: none\n- title: No reason\n", new[] { "'broken'", "why" })]
    [InlineData("### broken\n- kind: sequence\n- flow: parse\n- state: later\n" + Block, new[] { "'broken'", "before", "after" })]
    [InlineData("### broken\n- kind: class\n" + Block + Block, new[] { "'broken'", "mermaid" })]
    [InlineData("### broken\n- kind: class\n" + Block + "\n### broken\n- kind: class\n" + Block, new[] { "'broken'", "twice" })]
    [InlineData("### a\n- kind: sequence\n- flow: parse\n- state: before\n" + Block + "\n### b\n- kind: sequence\n- flow: parse\n- state: before\n" + Block,
        new[] { "'parse'", "before" })]
    [InlineData("### a\n- kind: sequence\n- flow: parse\n- state: after\n" + Block + "\n### b\n- kind: sequence\n- flow: parse\n- state: after\n" + Block,
        new[] { "'parse'", "after" })]
    [Trait("AC", "req-design.check-problems")]
    public void CheckSpec_ReportsOneProblemThatNamesTheEntry(string design, string[] expected)
    {
        var (code, problems) = CheckSpec(WorkshopWith(design));

        Assert.Equal(ExitCodes.Error, code);
        var problem = Assert.Single(problems);
        Assert.All(expected, text => Assert.Contains(text, problem, StringComparison.Ordinal));
    }

    private static string DesignText(string worktree)
    {
        var text = File.ReadAllText(new Workshop(worktree).ReqPath).Replace("\r\n", "\n");
        var start = text.IndexOf("## Design\n", StringComparison.Ordinal);
        return text[start..text.IndexOf("## Acceptance\n", StringComparison.Ordinal)];
    }

    [Fact]
    [Trait("AC", "req-design.rewrite-safe")]
    public void ProgressAndPhaseChanges_LeaveTheDesignAlone()
    {
        var worktree = WorkshopWith("### tricky\n- kind: sequence\n- why: A heading inside the diagram.\n\n" +
            Fence("sequenceDiagram\n## Progress\n\n- [ ] 1 not a step\n    A->>B: go"));
        var before = DesignText(worktree);

        Assert.Equal(ExitCodes.Ok, StudyWorkspace.Run(worktree, "progress", "set", "1", "done").Code);
        Assert.Equal(ExitCodes.Ok, StudyWorkspace.Run(worktree, "phase", "set", "target").Code);

        Assert.Equal(before, DesignText(worktree));
        var req = Show(worktree);
        Assert.Equal("target", Text(req["frontmatter"]!["phase"]));
        Assert.Equal(["done", "todo"], req["progress"]!["steps"]!.AsArray().Select(s => Text(s!["status"])));
    }

    [Theory]
    [InlineData("feat")]
    [InlineData("study")]
    [Trait("AC", "req-design.skeleton")]
    public void Start_WritesAnEmptyDesignSectionBetweenDecisionsAndAcceptance(string type)
    {
        var worktree = _w.Start(type, "parser");

        var sections = ReqDocument.Sections(StudyWorkspace.Req(worktree).Body);
        Assert.Equal(["Goal", "Decisions", "Design", "Acceptance", "Open", "Progress"], sections.Select(s => s.Name));
        var design = sections[2];
        Assert.StartsWith("<!--", design.Text.Trim(), StringComparison.Ordinal);
        Assert.Empty(design.Content);
        Assert.Empty(DesignOf(Show(worktree)));
    }
}
