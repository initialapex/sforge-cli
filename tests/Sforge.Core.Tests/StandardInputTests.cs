using System.Text;
using Sforge.Cli;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>
/// Program.StandardInput: standard input is UTF-8 whatever the console code page is, and a byte order mark
/// (PowerShell 5.1 pipes one in front) never reaches the command.
/// </summary>
public sealed class StandardInputTests : IDisposable
{
    private const string Text = "Line one.\r\n- 中文要點\r\n";

    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    private readonly TempRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    private static byte[] Utf8(string text, int marks) =>
        [.. Enumerable.Repeat(Bom, marks).SelectMany(b => b), .. Encoding.UTF8.GetBytes(text)];

    /// <summary>0: Git Bash; 1: a UTF-8 file; 2: PowerShell 5.1 with a UTF-8 $OutputEncoding, which writes the mark twice.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Utf8Bytes_AreReadAsUtf8_WithoutTheByteOrderMarks(int marks)
    {
        using var reader = Program.StandardInput(new MemoryStream(Utf8(Text, marks)));

        var read = reader.ReadToEnd();

        Assert.Equal(Text, read);
        Assert.DoesNotContain('﻿', read);
    }

    [Fact]
    public void ReviewReply_FromAPipeWithByteOrderMarks_WritesNoMarkAndKeepsTheChinese()
    {
        _repo.SetUpSforge();
        var started = TaskService.Start(new StartOptions(_repo.Root, "feat", "x", null, null, DateTimeOffset.UnixEpoch, null));
        Assert.Equal(ExitCodes.Ok, started.ExitCode);
        var worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "19700101-x");
        File.WriteAllText(Path.Combine(worktree, ".sforge", "review.json"),
            """
            {
              "nextId": 2,
              "comments": [ { "id": "c1", "anchor": "goal", "lineText": "The goal line.", "text": "Why this?",
                              "state": "sent", "replyTo": null, "resolved": false,
                              "createdAt": "2026-12-18T09:00:00+08:00", "round": 1 } ],
              "rounds": [ { "number": 1, "sentAt": "2026-12-18T09:05:00+08:00", "overall": null } ],
              "snapshot": null
            }
            """, new UTF8Encoding(false));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var stdin = Program.StandardInput(new MemoryStream(Utf8(Text, marks: 2)));
        var code = Program.Run(["review", "reply", "c1", "-"], stdin, stdout, stderr, worktree);

        Assert.True(code == ExitCodes.Ok, stderr.ToString() + stdout);
        var bytes = File.ReadAllBytes(Path.Combine(worktree, ".sforge", "review-replies.md"));
        Assert.Equal(-1, bytes.AsSpan().IndexOf(Bom));
        var content = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\n- 中文要點\n", content);
    }
}
