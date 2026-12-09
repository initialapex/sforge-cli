using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Sforge.Core.Release;

/// <summary>The titles of merged GitHub pull requests, read with gh.</summary>
internal static class GitHubPullRequests
{
    // Enough for the pull requests since one release; gh pages through them itself.
    private const string Limit = "1000";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The pull requests merged into <paramref name="baseBranch"/>, keyed by merge commit sha, or null when gh cannot
    /// answer (not installed, not signed in, offline): the CHANGELOG then falls back to the branch commits.
    /// </summary>
    public static IReadOnlyDictionary<string, MergedPullRequest>? Merged(string repositoryRoot, string baseBranch) =>
        Gh(repositoryRoot, "pr", "list", "--state", "merged", "--base", baseBranch, "--limit", Limit, "--json", "number,title,mergeCommit")
            is { } output ? Parse(output) : null;

    /// <summary>archive-pr: the URL of the merged pull request of <paramref name="branch"/>, or null.</summary>
    public static string? MergedUrl(string repositoryRoot, string branch)
    {
        if (Gh(repositoryRoot, "pr", "list", "--head", branch, "--state", "merged", "--json", "url") is not { } output)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            return document.RootElement.ValueKind == JsonValueKind.Array
                && document.RootElement.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first
                && first.TryGetProperty("url", out var url)
                    ? url.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The output of gh, or null when it cannot answer (not installed, not signed in, offline, timed out).</summary>
    private static string? Gh(string repositoryRoot, params string[] arguments)
    {
        var info = new ProcessStartInfo("gh")
        {
            WorkingDirectory = repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(Timeout))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return process.ExitCode == 0 ? stdout.GetAwaiter().GetResult() : null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Reads gh's JSON; pull requests without a merge commit are skipped.</summary>
    internal static IReadOnlyDictionary<string, MergedPullRequest>? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var merged = new Dictionary<string, MergedPullRequest>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("mergeCommit", out var commit) && commit.ValueKind == JsonValueKind.Object
                    && commit.TryGetProperty("oid", out var oid) && oid.GetString() is { Length: > 0 } sha)
                {
                    merged[sha] = new MergedPullRequest(item.GetProperty("number").GetInt32(), item.GetProperty("title").GetString() ?? string.Empty);
                }
            }

            return merged;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }
}
