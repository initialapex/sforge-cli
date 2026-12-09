using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sforge.Core.Tasks;

namespace Sforge.Core.Meeting;

/// <summary>An external process to run: the claude executable with its arguments.</summary>
public sealed record ProcessSpec(
    string File,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string WorkingDirectory);

/// <summary>Exit code and standard output lines; <paramref name="TimedOut"/> when the process was killed.</summary>
public sealed record ProcessResult(int ExitCode, IReadOnlyList<string> Output, bool TimedOut = false);

public interface IProcessRunner
{
    ProcessResult Run(ProcessSpec spec, TimeSpan timeout);
}

/// <summary>Runs a real process: arguments are passed one by one, so no shell quoting is involved.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    public ProcessResult Run(ProcessSpec spec, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(Resolve(spec.File))
        {
            WorkingDirectory = spec.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in spec.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        // A role must not inherit the lead's Claude Code session variables, and the role variables come only from
        // the spec: a background launch may start Claude Code's shared daemon, which passes its environment on to
        // every later background session.
        RoleProcessEnvironment.RemoveHostVariables(info.Environment, PersistentVariableNames());
        info.Environment.Remove(Participants.RoleVariable);
        info.Environment.Remove(Participants.ThreadVariable);
        foreach (var (name, value) in spec.Environment)
        {
            info.Environment[name] = value;
        }

        var output = new List<string>();
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (output)
                {
                    output.Add(e.Data);
                }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (output)
                {
                    output.Add("stderr: " + e.Data);
                }
            }
        };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return new ProcessResult(-1, [$"Cannot start {spec.File}: {e.Message}"]);
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // A background claude leaves a child that may keep the pipes open: wait for the process, not for the pipes.
        if (!process.WaitForExit(timeout))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It ended meanwhile.
            }

            return new ProcessResult(-1, Snapshot(output), TimedOut: true);
        }

        Thread.Sleep(200);
        return new ProcessResult(process.ExitCode, Snapshot(output));
    }

    /// <summary>
    /// Windows: the variable names a new terminal starts with (the registry's User and Machine environment).
    /// Elsewhere null, which selects the fixed list of host variables.
    /// </summary>
    private static HashSet<string>? PersistentVariableNames()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            foreach (var name in Environment.GetEnvironmentVariables(target).Keys.Cast<string>())
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static List<string> Snapshot(List<string> output)
    {
        lock (output)
        {
            return [.. output];
        }
    }

    /// <summary>The executable on PATH for a bare name such as <c>claude</c>; Windows needs the extension.</summary>
    private static string Resolve(string file)
    {
        if (Path.IsPathRooted(file) || !OperatingSystem.IsWindows() || Path.HasExtension(file))
        {
            return file;
        }

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            if (folder.Length > 0 && File.Exists(Path.Combine(folder, file + ".exe")))
            {
                return Path.Combine(folder, file + ".exe");
            }
        }

        return file;
    }
}

/// <summary>Disallowed tools of a read-only role (role-access).</summary>
public static class RoleTools
{
    public const string ReadOnlyDisallowed = "Edit,Write,MultiEdit,NotebookEdit";
}

/// <summary>
/// <c>.sforge/role-sessions.json</c>: the session each role runs in, per backend, and the headless session's cost
/// so far (Claude Code reports the session total).
/// </summary>
public static class RoleSessions
{
    public const string FileName = "role-sessions.json";

    public sealed record Entry(string SessionId, decimal TotalCost);

    private static string PathOf(string worktree) => Path.Combine(worktree, Workshop.LocalFolderName, FileName);

    public static Entry? Get(string worktree, string backend, string role)
    {
        var root = Load(worktree);
        return root[backend]?[role] is JsonObject entry && entry["sessionId"]?.GetValue<string>() is { } id
            ? new Entry(id, entry["totalCost"]?.GetValue<decimal>() ?? 0m)
            : null;
    }

    public static void Set(string worktree, string backend, string role, Entry entry)
    {
        var root = Load(worktree);
        if (root[backend] is not JsonObject sessions)
        {
            sessions = [];
            root[backend] = sessions;
        }

        sessions[role] = new JsonObject { ["sessionId"] = entry.SessionId, ["totalCost"] = entry.TotalCost };
        var path = PathOf(worktree);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// Stops the background role sessions of <paramref name="worktree"/> with <c>claude stop</c>, run from
    /// <paramref name="workingDirectory"/> so that no stop command holds the folder. Best effort: a session that
    /// already ended answers with an error, which is ignored. Their conversations are kept.
    /// </summary>
    public static int StopBackground(string worktree, string workingDirectory, IProcessRunner runner)
    {
        if (Load(worktree)[BackgroundBackend.Key] is not JsonObject sessions)
        {
            return 0;
        }

        var stopped = 0;
        foreach (var (_, node) in sessions)
        {
            if (node?["sessionId"]?.GetValue<string>() is not { Length: > 0 } id)
            {
                continue;
            }

            runner.Run(new ProcessSpec("claude", ["stop", id[..Math.Min(8, id.Length)]], new Dictionary<string, string>(), workingDirectory),
                TimeSpan.FromMinutes(1));
            stopped++;
        }

        return stopped;
    }

    private static JsonObject Load(string worktree)
    {
        var path = PathOf(worktree);
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject root ? root : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>The environment every role process gets: its role name and its thread (role-identity).</summary>
internal static class RoleEnvironment
{
    public static Dictionary<string, string> Of(RoleTurn turn) => new()
    {
        [Participants.RoleVariable] = turn.Role.Name,
        [Participants.ThreadVariable] = turn.ThreadId,
    };
}

/// <summary>
/// Terminal mode: each role is a <c>claude --bg</c> session named <c>&lt;workshop&gt;-&lt;role&gt;</c> that the
/// developer can attach to (background-roles).
/// </summary>
public sealed class BackgroundBackend(IProcessRunner runner, Func<DateTimeOffset> clock, Action<TimeSpan> sleep, string? pluginDir)
    : IRoleBackend
{
    public const string Key = "background";

    /// <summary>The time a <c>claude</c> command line itself may take (not the role's turn).</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(1);

    private IProcessRunner Runner { get; } = runner;

    private Func<DateTimeOffset> Clock { get; } = clock;

    private Action<TimeSpan> Sleep { get; } = sleep;

    private string? PluginDir { get; } = pluginDir;

    public TurnResult RunTurn(RoleTurn turn)
    {
        var workshop = new Workshop(turn.Worktree);
        var deadline = Clock() + turn.Timeout;
        var known = RoleSessions.Get(turn.Worktree, Key, turn.Role.Name);
        if (known is not null && SessionStates.Load(workshop, known.SessionId) is { } previous)
        {
            // Resuming a running session, or resuming with flags, starts a copy: stop it, then resume it bare.
            Runner.Run(Spec(turn, ["stop", known.SessionId[..Math.Min(8, known.SessionId.Length)]]), CommandTimeout);
            var resumed = Runner.Run(Spec(turn, ["--bg", "--resume", known.SessionId, turn.Prompt]), CommandTimeout);
            return resumed.ExitCode != 0
                ? new TurnResult(TurnEnd.Failed, known.SessionId, Detail: Describe(resumed))
                : Wait(workshop, known.SessionId, previous.Stops, deadline);
        }

        var before = SessionStates.LoadAll(workshop).Select(s => s.SessionId).ToHashSet(StringComparer.Ordinal);
        var arguments = new List<string>
        {
            "--bg", "--name", $"{turn.WorkshopId}-{turn.Role.Name}", "--agent", turn.Role.Agent,
            "--settings", WriteSettings(turn),
        };
        if (turn.Role.Model is not null)
        {
            arguments.AddRange(["--model", turn.Role.Model]);
        }

        if (turn.Role.Access == RoleAccess.Read)
        {
            arguments.AddRange(["--disallowedTools", RoleTools.ReadOnlyDisallowed]);
        }

        if (PluginDir is not null)
        {
            arguments.AddRange(["--plugin-dir", PluginDir]);
        }

        // A variadic option such as --disallowedTools would take the prompt as one more value.
        arguments.AddRange(["--", turn.Prompt]);
        var started = Runner.Run(Spec(turn, arguments), CommandTimeout);
        if (started.ExitCode != 0)
        {
            return new TurnResult(TurnEnd.Failed, Detail: Describe(started));
        }

        // The role's own SessionStart hook writes its state file; that is how its session id becomes known.
        while (true)
        {
            var session = SessionStates.LoadAll(workshop)
                .Where(s => s.Role == turn.Role.Name && !before.Contains(s.SessionId))
                .OrderByDescending(s => s.UpdatedAt)
                .FirstOrDefault();
            if (session is not null)
            {
                RoleSessions.Set(turn.Worktree, Key, turn.Role.Name, new RoleSessions.Entry(session.SessionId, 0m));
                return Wait(workshop, session.SessionId, 0, deadline);
            }

            if (Clock() >= deadline)
            {
                return new TurnResult(TurnEnd.Timeout, Detail: $"No session of {turn.Role.Name} reported a start.");
            }

            Sleep(MeetRunner.PollInterval);
        }
    }

    /// <summary>Waits until the session's Stop hook counts one more turn, or it waits for a permission prompt.</summary>
    private TurnResult Wait(Workshop workshop, string sessionId, int stopsBefore, DateTimeOffset deadline)
    {
        while (true)
        {
            var state = SessionStates.Load(workshop, sessionId);
            if (state is { State: "idle" } && state.Stops > stopsBefore)
            {
                return new TurnResult(TurnEnd.Done, sessionId);
            }

            if (state is { State: "waiting" })
            {
                return new TurnResult(TurnEnd.Blocked, sessionId);
            }

            if (Clock() >= deadline)
            {
                return new TurnResult(TurnEnd.Timeout, sessionId);
            }

            Sleep(MeetRunner.PollInterval);
        }
    }

    /// <summary>
    /// The role's settings file, <c>.sforge/roles/&lt;role&gt;.settings.json</c>: its <c>env</c> gives the session its
    /// role. Background sessions run under one shared daemon whose environment they inherit, so the launcher's
    /// environment cannot carry the role; a bare <c>--resume</c> keeps the saved <c>--settings</c>.
    /// </summary>
    private static string WriteSettings(RoleTurn turn)
    {
        var folder = Path.Combine(turn.Worktree, Workshop.LocalFolderName, "roles");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, turn.Role.Name + ".settings.json");
        var settings = new JsonObject { ["env"] = new JsonObject { [Participants.RoleVariable] = turn.Role.Name } };
        File.WriteAllText(path, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return path;
    }

    /// <summary>A claude command line of the background backend: no role variables (see <see cref="WriteSettings"/>).</summary>
    private static ProcessSpec Spec(RoleTurn turn, IReadOnlyList<string> arguments) =>
        new("claude", arguments, new Dictionary<string, string>(), turn.Worktree);

    internal static string Describe(ProcessResult result) =>
        $"exit code {result.ExitCode}" + (result.Output.Count > 0 ? ": " + string.Join(" ", result.Output.TakeLast(5)) : string.Empty);
}

/// <summary>
/// The app and the tests: each turn is one <c>claude -p</c> process that resumes the role's session (headless-roles).
/// </summary>
public sealed class HeadlessBackend(IProcessRunner runner, string sforgePath, string? pluginDir) : IRoleBackend
{
    public const string Key = "headless";

    private IProcessRunner Runner { get; } = runner;

    private string SforgePath { get; } = sforgePath;

    private string? PluginDir { get; } = pluginDir;

    public TurnResult RunTurn(RoleTurn turn)
    {
        var known = RoleSessions.Get(turn.Worktree, Key, turn.Role.Name);
        var sessionId = known?.SessionId ?? Guid.NewGuid().ToString();
        var arguments = new List<string> { "-p" };
        arguments.AddRange(known is null ? ["--session-id", sessionId] : ["--resume", sessionId]);
        arguments.AddRange(["--agent", turn.Role.Agent, "--output-format", "stream-json", "--verbose"]);
        arguments.AddRange(["--allowedTools", AllowedTools(turn.Role.Access)]);
        if (turn.Role.Model is not null)
        {
            arguments.AddRange(["--model", turn.Role.Model]);
        }

        if (turn.Role.Access == RoleAccess.Read)
        {
            arguments.AddRange(["--disallowedTools", RoleTools.ReadOnlyDisallowed]);
        }

        if (PluginDir is not null)
        {
            arguments.AddRange(["--plugin-dir", PluginDir]);
        }

        arguments.AddRange(["--", turn.Prompt]);
        var result = Runner.Run(new ProcessSpec("claude", arguments, RoleEnvironment.Of(turn), turn.Worktree), turn.Timeout);
        if (result.TimedOut)
        {
            return new TurnResult(TurnEnd.Timeout, sessionId);
        }

        var final = result.Output.Select(Parse).LastOrDefault(n => n?["type"]?.GetValue<string>() == "result");
        if (final is null)
        {
            return new TurnResult(TurnEnd.Failed, sessionId, Detail: BackgroundBackend.Describe(result));
        }

        var reported = final["session_id"]?.GetValue<string>() ?? sessionId;
        var total = final["total_cost_usd"]?.GetValue<decimal>() ?? 0m;
        var cost = known is not null && reported == known.SessionId ? Math.Max(0m, total - known.TotalCost) : total;
        RoleSessions.Set(turn.Worktree, Key, turn.Role.Name, new RoleSessions.Entry(reported, total));
        var failed = final["is_error"]?.GetValue<bool>() == true || result.ExitCode != 0;
        return failed
            ? new TurnResult(TurnEnd.Failed, reported, cost, final["subtype"]?.GetValue<string>() ?? BackgroundBackend.Describe(result))
            : new TurnResult(TurnEnd.Done, reported, cost);
    }

    /// <summary>
    /// A headless session cannot ask: it may run sforge thread commands and read; a role that may edit may also use
    /// the edit tools (the pre-edit hook keeps a scratch role inside <c>.sforge/scratch</c>). The first entry is the
    /// command the wake sentence names (command-form): Claude Code matches the rule against the command text.
    /// </summary>
    private string AllowedTools(RoleAccess access)
    {
        var tools = new List<string>
        {
            $"Bash({MeetRunner.CommandOf(SforgePath)} thread *)", $"Bash({SforgePath} thread *)", "Bash(sforge thread *)", "Read", "Glob", "Grep",
        };
        if (access != RoleAccess.Read)
        {
            tools.AddRange(["Edit", "Write", "MultiEdit"]);
        }

        return string.Join(",", tools.Distinct(StringComparer.Ordinal));
    }

    private static JsonNode? Parse(string line)
    {
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Which backend runs the roles of a meet run.</summary>
public static class MeetBackends
{
    /// <summary>
    /// Background sessions by default. Background sessions report no cost, so a cost limit runs the roles headless,
    /// and a cost limit with an explicit background backend is refused instead of silently not holding.
    /// </summary>
    public static (string? Backend, string? Error) Choose(string? requested, decimal? maxCost)
    {
        var backend = requested ?? (maxCost is null ? BackgroundBackend.Key : HeadlessBackend.Key);
        if (backend is not (BackgroundBackend.Key or HeadlessBackend.Key))
        {
            return (null, $"Unknown backend '{backend}': use {BackgroundBackend.Key} or {HeadlessBackend.Key}.");
        }

        if (backend == BackgroundBackend.Key && maxCost is not null)
        {
            return (null, "Background role sessions do not report their cost, so --max-cost cannot hold there. " +
                "Leave --backend out (a cost limit runs the roles headless) or pass --backend headless.");
        }

        return (backend, null);
    }
}
