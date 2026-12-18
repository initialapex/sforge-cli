using System.Text.Json;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Meeting;
using Sforge.Core.Repo;
using Sforge.Core.Setup;

namespace Sforge.Core.Issues;

/// <summary>What a tracker call printed on standard output, or why it failed in words for the developer.</summary>
internal sealed record TrackerReply(string Output, string? Error);

/// <summary>
/// The repository's one issue tracker (one-tracker, platforms): gh or glab as <c>.sforge.json</c> sets the platform,
/// run in the main checkout for the host of the configured remote, with the developer's own login. A failed call is
/// explained the way doctor's host-login check explains it: not installed, not logged in, or the tool's own error.
/// </summary>
internal sealed class IssueTracker
{
    private const string StandardError = "stderr: ";

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);
    private static readonly IReadOnlyDictionary<string, string> NoEnvironment = new Dictionary<string, string>();

    private readonly IProcessRunner _runner;
    private readonly IReadOnlyList<string> _repo;
    private string _program;

    private IssueTracker(IssueCli cli, string mainRoot, string host, IReadOnlyList<string> repo, IProcessRunner runner)
    {
        Cli = cli;
        MainRoot = mainRoot;
        Host = host;
        _repo = repo;
        _runner = runner;
        _program = cli.Tool.Name;
    }

    public IssueCli Cli { get; }

    public string MainRoot { get; }

    public string Host { get; }

    /// <summary>The tracker of the repository around <paramref name="directory"/>, or the reason it has none. Runs no tool.</summary>
    public static (IssueTracker? Tracker, Outcome? Error) Open(string directory, IProcessRunner runner)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return (null, Outcome.Error($"{directory} is not inside a git repository."));
        }

        var config = SforgeConfig.Locate(location);
        if (IssueCli.For(config.Platform) is not { } cli)
        {
            return (null, Outcome.Error(
                $"This repository has no issue tracker: \"platform\" in {SforgeConfig.FileName} is \"{config.Platform}\". " +
                "Set it to github or gitlab."));
        }

        var url = new GitRunner(location.MainRoot).TryRun("remote", "get-url", config.Remote) is { Success: true } r ? r.Output : null;
        if (url is null || PlatformDetector.HostOf(url) is not { } host)
        {
            return (null, Outcome.Error(
                $"The remote '{config.Remote}' ({SforgeConfig.FileName} \"remote\") has no URL, so sforge cannot tell where the issues are."));
        }

        return (new IssueTracker(cli, location.MainRoot, host, cli.RepoArguments(url, host), runner), null);
    }

    /// <summary>Runs one issue call; <paramref name="action"/> (such as "Reading issue #12") starts the failure message.</summary>
    public TrackerReply Run(string action, IReadOnlyList<string> arguments)
    {
        var result = Start([.. arguments, .. _repo]);
        if (result.ExitCode == 0 && !result.TimedOut)
        {
            return new TrackerReply(string.Join("\n", result.Output.Where(l => !l.StartsWith(StandardError, StringComparison.Ordinal))), null);
        }

        return new TrackerReply(string.Empty, Explain(action, result));
    }

    /// <summary>Runs a call whose output is JSON and maps it with <paramref name="parse"/>; a malformed answer is an error.</summary>
    public (T? Value, Outcome? Error) Read<T>(string action, IReadOnlyList<string> arguments, Func<string, T> parse)
        where T : class
    {
        var reply = Run(action, arguments);
        if (reply.Error is { } error)
        {
            return (null, Outcome.Error(error));
        }

        try
        {
            return (parse(reply.Output), null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return (null, Outcome.Error($"{action} failed: {Cli.Tool.Name} answered with JSON that sforge does not understand ({exception.Message})."));
        }
    }

    /// <summary>A line of process output without the marker of standard error.</summary>
    public static string WithoutStream(string line) =>
        line.StartsWith(StandardError, StringComparison.Ordinal) ? line[StandardError.Length..] : line;

    private ProcessResult Start(IReadOnlyList<string> arguments)
    {
        var result = _runner.Run(new ProcessSpec(_program, arguments, NoEnvironment, MainRoot), CallTimeout);

        // The offline package bundles glab.exe next to sforge.exe (PlatformDetector.RunGlabStatus).
        if (!Started(result) && Cli.Tool == HostTool.GitLab && _program == Cli.Tool.Name && BundledGlab() is { } bundled)
        {
            _program = bundled;
            result = _runner.Run(new ProcessSpec(_program, arguments, NoEnvironment, MainRoot), CallTimeout);
        }

        return result;
    }

    private string Explain(string action, ProcessResult result)
    {
        var tool = Cli.Tool;
        if (!Started(result))
        {
            return $"{tool.NotInstalled} Install it: {tool.InstallCommand}";
        }

        if (result.TimedOut)
        {
            return $"{action} failed: {tool.Name} did not answer within {CallTimeout.TotalSeconds:0} seconds.";
        }

        if (Cli.MeansNotLoggedIn(result) || !Cli.IsLoggedIn(Start(Cli.AuthStatus(Host)), Host))
        {
            return $"{tool.NotLoggedIn(Host)} Log in: {tool.LoginCommand(Host)}";
        }

        return $"{action} failed: {ErrorLine(result)}";
    }

    /// <summary>The first line of standard error, else of the output; the tool's own words for what went wrong.</summary>
    private static string ErrorLine(ProcessResult result)
    {
        var errors = result.Output.Where(l => l.StartsWith(StandardError, StringComparison.Ordinal)).Select(WithoutStream);
        var line = errors.Concat(result.Output.Select(WithoutStream)).FirstOrDefault(l => l.Trim().Length > 0);
        return line?.Trim() ?? $"exit code {result.ExitCode}.";
    }

    /// <summary>False when the program could not be started (the runner's "Cannot start" answer).</summary>
    private static bool Started(ProcessResult result) =>
        !(result.ExitCode == -1 && !result.TimedOut && result.Output.FirstOrDefault()?.StartsWith("Cannot start", StringComparison.Ordinal) == true);

    /// <summary>glab.exe next to this sforge.exe; null when this process is not sforge or there is none.</summary>
    private static string? BundledGlab()
    {
        var exe = Environment.ProcessPath;
        if (exe is null || !string.Equals(Path.GetFileNameWithoutExtension(exe), "sforge", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = Path.Combine(Path.GetDirectoryName(exe)!, "glab.exe");
        return File.Exists(path) ? path : null;
    }
}
