using System.Diagnostics;
using System.Text;

namespace Sforge.Core.Git;

/// <summary>Result of one git invocation.</summary>
public sealed record GitResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0;

    /// <summary>Standard output without the trailing line break.</summary>
    public string Output => StdOut.TrimEnd('\r', '\n');
}

/// <summary>Thrown when a git command that must succeed fails.</summary>
public sealed class GitException(string command, GitResult result)
    : Exception($"git {command} failed ({result.ExitCode}): {result.StdErr.Trim()}")
{
    public GitResult Result { get; } = result;
}

/// <summary>Runs git commands in a working directory.</summary>
public sealed class GitRunner(string workingDirectory)
{
    public string WorkingDirectory { get; } = workingDirectory;

    /// <summary>Runs git and returns the result without throwing on a non-zero exit code.</summary>
    public GitResult TryRun(params string[] args) => TryRun(Timeout.InfiniteTimeSpan, args);

    /// <summary>
    /// Runs git like <see cref="TryRun(string[])"/>, but kills git and its children (ssh, a credential helper) when it
    /// runs longer than <paramref name="timeout"/>; the result then has exit code -1.
    /// </summary>
    public GitResult TryRun(TimeSpan timeout, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        // Never let git open an editor or ask for credentials interactively.
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_EDITOR"] = "true";

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start git.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            return new GitResult(-1, stdout.Result, $"git {string.Join(' ', args)} timed out after {timeout.TotalSeconds:0} s.");
        }

        process.WaitForExit();
        return new GitResult(process.ExitCode, stdout.Result, stderr.Result);
    }

    /// <summary>Runs git and throws <see cref="GitException"/> on a non-zero exit code.</summary>
    public GitResult Run(params string[] args)
    {
        var result = TryRun(args);
        if (!result.Success)
        {
            throw new GitException(string.Join(' ', args), result);
        }

        return result;
    }

    public bool BranchExists(string branch) =>
        TryRun("show-ref", "--verify", "--quiet", $"refs/heads/{branch}").Success;

    public bool RemoteBranchExists(string remote, string branch) =>
        TryRun("show-ref", "--verify", "--quiet", $"refs/remotes/{remote}/{branch}").Success;

    public bool HasRemote(string remote) =>
        TryRun("remote", "get-url", remote).Success;

    public string? CurrentBranch()
    {
        var result = TryRun("symbolic-ref", "--quiet", "--short", "HEAD");
        return result.Success ? result.Output : null;
    }

    /// <summary>True when <paramref name="commit"/> is reachable from <paramref name="target"/>.</summary>
    public bool IsAncestor(string commit, string target) =>
        TryRun("merge-base", "--is-ancestor", commit, target).Success;
}
