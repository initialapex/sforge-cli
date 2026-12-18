using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

/// <summary>
/// Answers gh and glab for the issue tests and records every call. An answer matches a call of the same program
/// whose arguments contain the answer's arguments in the same order (other arguments, such as --json fields or
/// --repo, may come between); the longest matching answer wins. A call without an answer cannot be started.
/// </summary>
public sealed class FakeTracker : IProcessRunner
{
    private readonly List<(string[] Key, ProcessResult Result)> _answers = [];

    public List<string[]> Calls { get; } = [];

    /// <summary>Answers calls like <paramref name="commandLine"/> (words split on spaces) with the exit code and lines.</summary>
    public void Answer(string commandLine, int exitCode, params string[] output) =>
        _answers.Add((commandLine.Split(' '), new ProcessResult(exitCode, output)));

    public ProcessResult Run(ProcessSpec spec, TimeSpan timeout)
    {
        string[] call = [Path.GetFileNameWithoutExtension(spec.File), .. spec.Arguments];
        Calls.Add(call);
        var match = _answers.Where(a => a.Key[0] == call[0] && InOrder(a.Key[1..], call[1..]))
            .OrderByDescending(a => a.Key.Length)
            .Select(a => a.Result)
            .FirstOrDefault();
        return match ?? new ProcessResult(-1, [$"Cannot start {spec.File}: not found"]);
    }

    /// <summary>The calls of <paramref name="program"/> whose arguments contain <paramref name="words"/> in order.</summary>
    public List<string[]> CallsOf(string program, params string[] words) =>
        [.. Calls.Where(c => c[0] == program && InOrder(words, c[1..]))];

    /// <summary>Every value given to <paramref name="option"/> in a call: <c>--x v</c>, <c>--x=v</c>, and comma lists.</summary>
    public static List<string> Values(string[] call, string option)
    {
        var values = new List<string>();
        for (var i = 0; i < call.Length; i++)
        {
            if (call[i] == option && i + 1 < call.Length)
            {
                values.AddRange(call[i + 1].Split(','));
            }
            else if (call[i].StartsWith(option + "=", StringComparison.Ordinal))
            {
                values.AddRange(call[i][(option.Length + 1)..].Split(','));
            }
        }

        return values;
    }

    private static bool InOrder(string[] words, string[] arguments)
    {
        var next = 0;
        foreach (var argument in arguments)
        {
            if (next < words.Length && argument == words[next])
            {
                next++;
            }
        }

        return next == words.Length;
    }
}

/// <summary>A repository set up with sforge whose tracker is faked; commands run through the CLI entry point.</summary>
public sealed class IssueRepo : IDisposable
{
    public TempRepo Repo { get; } = new();

    public FakeTracker Tracker { get; } = new();

    /// <summary>
    /// Sets up sforge with <paramref name="platform"/>. With <paramref name="remoteUrl"/> origin is that URL and is
    /// never fetched from (for commands that do not fetch); without it origin is a local bare repository.
    /// </summary>
    public IssueRepo(string platform = "github", string? remoteUrl = "https://github.com/o/r.git")
    {
        Repo.SetUpSforge();
        if (remoteUrl is null)
        {
            Repo.AddOrigin();
        }
        else
        {
            Repo.Git.Run("remote", "add", "origin", remoteUrl);
        }

        SetPlatform(platform);
        Tracker.Answer("gh auth status", 0, "github.com", "  ✓ Logged in to github.com account o (keyring)");
        Tracker.Answer("glab auth status", 0, "stderr: gitlab.example.com", "stderr:   ✓ Logged in to gitlab.example.com as o");
    }

    /// <summary>Writes the main checkout's <c>.sforge.json</c> with <paramref name="platform"/>.</summary>
    public void SetPlatform(string platform) =>
        File.WriteAllText(Path.Combine(Repo.Root, ".sforge.json"),
            $$"""{ "version": 1, "baseBranch": "develop", "mainBranch": "main", "remote": "origin", "platform": "{{platform}}" }""");

    public (int Code, string Out, string Err) Run(string cwd, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = Program.Run(args, new StringReader(string.Empty), stdout, stderr, cwd, Tracker);
        return (code, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Runs in the main checkout with <c>--json</c> and returns the payload (exitCode, message, data).</summary>
    public JsonObject Json(params string[] args) => JsonIn(Repo.Root, args);

    public JsonObject JsonIn(string cwd, params string[] args)
    {
        var (_, output, error) = Run(cwd, [.. args, "--json"]);
        Assert.True(output.Trim().Length > 0, $"No JSON output. stderr: {error}");
        return JsonNode.Parse(output)!.AsObject();
    }

    /// <summary>Records <c>issue: <paramref name="url"/></c> in the frontmatter of the req file in <paramref name="worktree"/>.</summary>
    public static void LinkIssue(string worktree, string url)
    {
        var path = new Tasks.Workshop(worktree).ReqPath;
        var text = File.ReadAllText(path);
        var created = text.IndexOf("\ncreated: ", StringComparison.Ordinal);
        Assert.True(created > 0, "The req file has no created line.");
        File.WriteAllText(path, text.Insert(created + 1, $"issue: {url}\n"));
    }

    public void Dispose() => Repo.Dispose();
}
