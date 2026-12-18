using System.Text;
using Sforge.Cli;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>sforge review reply: the agent's answer to a comment of the app's spec review (sforge-app #35).</summary>
public sealed class ReviewReplyTests : IDisposable
{
    private readonly TempRepo _repo = new();
    private readonly string _worktree;

    public ReviewReplyTests()
    {
        _repo.SetUpSforge();
        var started = TaskService.Start(new StartOptions(_repo.Root, "feat", "x", null, null, DateTimeOffset.UnixEpoch, null));
        Assert.Equal(ExitCodes.Ok, started.ExitCode);
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "19700101-x");
    }

    public void Dispose() => _repo.Dispose();

    private string RepliesPath => Path.Combine(_worktree, ".sforge", "review-replies.md");

    /// <summary>A review.json as sforge-app writes it: Web defaults, camelCase enum values.</summary>
    private void WriteReview(params (string Id, string State)[] comments)
    {
        var items = comments.Select(c =>
            $$"""
                {
                  "id": "{{c.Id}}",
                  "anchor": "goal",
                  "lineText": "The goal line.",
                  "text": "Why this?",
                  "state": "{{c.State}}",
                  "replyTo": null,
                  "resolved": false,
                  "createdAt": "2026-12-18T09:00:00+08:00",
                  "round": {{(c.State == "sent" ? "1" : "null")}}
                }
            """);
        var json =
            $$"""
            {
              "nextId": {{comments.Length + 1}},
              "comments": [
            {{string.Join(",\n", items)}}
              ],
              "rounds": [ { "number": 1, "sentAt": "2026-12-18T09:05:00+08:00", "overall": null } ],
              "snapshot": null
            }
            """;
        File.WriteAllText(Path.Combine(_worktree, ".sforge", "review.json"), json, new UTF8Encoding(false));
    }

    private static (int Code, string Out, string Err) Run(string cwd, string stdin, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run(args, new StringReader(stdin), stdout, stderr, cwd);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private (int Code, string Out, string Err) Reply(params string[] args) =>
        Run(_worktree, string.Empty, ["review", "reply", .. args]);

    /// <summary>The replies as sforge-app's ReviewReplies.Parse reads them: the trimmed text under each "## c&lt;n&gt;".</summary>
    private static Dictionary<string, List<string>> ParseLikeTheApp(string markdown)
    {
        var replies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? id = null;
        var text = new StringBuilder();

        void Flush()
        {
            if (id is not null)
            {
                if (!replies.TryGetValue(id, out var list))
                {
                    replies[id] = list = [];
                }

                list.Add(text.ToString().Trim());
            }
        }

        foreach (var line in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var heading = line.StartsWith("## ", StringComparison.Ordinal) ? line[3..].Trim() : null;
            if (heading is { Length: > 1 } && heading[0] == 'c' && heading[1..].All(char.IsAsciiDigit))
            {
                Flush();
                id = heading;
                text.Clear();
            }
            else if (id is not null)
            {
                text.Append(line).Append('\n');
            }
        }

        Flush();
        return replies;
    }

    [Fact]
    [Trait("AC", "review-reply.append")]
    public void Replies_AreAppendedInTheAppsFormat()
    {
        WriteReview(("c1", "sent"), ("c2", "sent"));

        var first = Reply("c1", "Changed the Goal.");
        Assert.True(first.Code == ExitCodes.Ok, first.Err + first.Out);
        Assert.Equal(["Changed the Goal."], ParseLikeTheApp(File.ReadAllText(RepliesPath))["c1"]);

        Assert.Equal(ExitCodes.Ok, Reply("c2", "Kept it.").Code);
        Assert.Equal(ExitCodes.Ok, Reply("c1", "One more note.").Code);

        var content = File.ReadAllText(RepliesPath);
        var headings = content.Replace("\r\n", "\n").Split('\n').Where(l => l.StartsWith("## ", StringComparison.Ordinal)).ToList();
        Assert.Equal(["## c1", "## c2", "## c1"], headings);
        var parsed = ParseLikeTheApp(content);
        Assert.Equal(["Changed the Goal.", "One more note."], parsed["c1"]);
        Assert.Equal(["Kept it."], parsed["c2"]);
    }

    [Fact]
    [Trait("AC", "review-reply.stdin")]
    public void ADash_ReadsTheReplyFromStandardInput()
    {
        WriteReview(("c1", "sent"), ("c2", "sent"));

        var result = Run(_worktree, "Line one.\r\n\r\n- a point\r\n", "review", "reply", "c2", "-");

        Assert.True(result.Code == ExitCodes.Ok, result.Err + result.Out);
        var content = File.ReadAllText(RepliesPath);
        Assert.DoesNotContain("\r", content);
        Assert.Equal(["Line one.\n\n- a point"], ParseLikeTheApp(content)["c2"]);
    }

    [Fact]
    [Trait("AC", "review-reply.unknown-id")]
    public void AnUnknownOrUnsentId_IsRefused()
    {
        WriteReview(("c1", "sent"), ("c2", "sent"), ("c3", "draft"));
        Assert.True(Reply("c1", "Fine.").Code == ExitCodes.Ok);
        var before = File.ReadAllText(RepliesPath);

        var unknown = Reply("c9", "x");
        Assert.Equal(ExitCodes.Error, unknown.Code);
        var message = unknown.Err + unknown.Out;
        Assert.Contains("c9", message);
        Assert.Contains("c1", message);
        Assert.Contains("c2", message);

        var draft = Reply("c3", "x");
        Assert.Equal(ExitCodes.Error, draft.Code);

        Assert.Equal(before, File.ReadAllText(RepliesPath));
    }

    [Fact]
    [Trait("AC", "review-reply.no-review")]
    public void WithoutAReviewOrOutsideAWorkshop_IsRefused()
    {
        var noReview = Reply("c1", "x");
        Assert.Equal(ExitCodes.Error, noReview.Code);
        Assert.Contains("review", (noReview.Err + noReview.Out).ToLowerInvariant());
        Assert.False(File.Exists(RepliesPath), "review reply created review-replies.md without a review");

        var outside = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "plain");
        Directory.CreateDirectory(outside);
        var notWorkshop = Run(outside, string.Empty, "review", "reply", "c1", "x");
        Assert.Equal(ExitCodes.Error, notWorkshop.Code);
        Assert.Contains("not inside a workshop", notWorkshop.Err + notWorkshop.Out);
    }

    [Fact]
    [Trait("AC", "review-reply.bad-text")]
    public void AnEmptyTextOrAHeadingLine_IsRefused()
    {
        WriteReview(("c1", "sent"), ("c2", "sent"));
        Assert.True(Reply("c1", "Fine.").Code == ExitCodes.Ok);
        var before = File.ReadAllText(RepliesPath);

        Assert.Equal(ExitCodes.Error, Reply("c1", "   ").Code);

        var heading = Run(_worktree, "Done.\n## c2\nmore", "review", "reply", "c1", "-");
        Assert.Equal(ExitCodes.Error, heading.Code);
        Assert.Contains("## c2", heading.Err + heading.Out);

        Assert.Equal(before, File.ReadAllText(RepliesPath));
    }

    [Fact]
    [Trait("AC", "review-reply.usage")]
    public void Usage_ShowsTheReplyLine_AndHelpWritesNothing()
    {
        const string line = "sforge review reply <comment id>";

        var bare = Run(_worktree, string.Empty, "review");
        Assert.Equal(ExitCodes.Usage, bare.Code);
        Assert.Contains(line, bare.Err + bare.Out);

        var noText = Run(_worktree, string.Empty, "review", "reply", "c1");
        Assert.Equal(ExitCodes.Usage, noText.Code);
        Assert.Contains(line, noText.Err + noText.Out);

        var help = Run(_worktree, string.Empty, "help", "review");
        Assert.Equal(ExitCodes.Ok, help.Code);
        Assert.Contains("review reply <comment id>", help.Out);
        Assert.False(File.Exists(RepliesPath));
    }
}
