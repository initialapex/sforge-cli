using System.Text.Json;

namespace Sforge.Core.Tasks;

/// <summary>Agent activity in a workshop, written by hooks so that the app sees it (APP-04).</summary>
public enum AgentState
{
    Idle,
    Running,
    Waiting,
}

/// <summary>The state of one Claude Code session in a workshop: <c>.sforge/sessions/&lt;session id&gt;.json</c>.</summary>
public sealed class SessionState
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public string SessionId { get; set; } = string.Empty;

    /// <summary>The role of the session: <c>SFORGE_ROLE</c>, else the agent without its plugin prefix, else lead.</summary>
    public string Role { get; set; } = "lead";

    /// <summary>idle, running, or waiting.</summary>
    public string State { get; set; } = "idle";

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Turns the session finished (Stop hook); meet run waits for this to grow.</summary>
    public int Stops { get; set; }
}

/// <summary>Per-session state files (session-state): one writer per file, so sessions never overwrite each other.</summary>
public static class SessionStates
{
    public const string FolderName = "sessions";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string Folder(Workshop workshop) => Path.Combine(workshop.LocalFolder, FolderName);

    public static string ToKey(AgentState state) => state.ToString().ToLowerInvariant();

    public static bool TryParseState(string? text, out AgentState state) =>
        Enum.TryParse(text, ignoreCase: true, out state) && Enum.IsDefined(state);

    /// <summary>Writes the session's state; <paramref name="turnEnded"/> counts a finished turn.</summary>
    public static void Write(Workshop workshop, string sessionId, string role, AgentState state, DateTimeOffset now, bool turnEnded)
    {
        var path = PathOf(workshop, sessionId);
        var previous = TryLoad(path);
        var file = new SessionState
        {
            SessionId = sessionId,
            Role = role,
            State = ToKey(state),
            UpdatedAt = now,
            Stops = (previous?.Stops ?? 0) + (turnEnded ? 1 : 0),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // A temporary file of this session only: a reader never sees half a file, and sessions never share one.
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(file, JsonOptions) + "\n");
        File.Move(temp, path, overwrite: true);
    }

    public static IReadOnlyList<SessionState> LoadAll(Workshop workshop)
    {
        var folder = Folder(workshop);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.json").Select(TryLoad).OfType<SessionState>().ToList()
            : [];
    }

    public static SessionState? Load(Workshop workshop, string sessionId) => TryLoad(PathOf(workshop, sessionId));

    /// <summary>waiting if any session waits, else running if any runs, else idle.</summary>
    public static string Aggregate(IEnumerable<SessionState> sessions) => Aggregate(sessions.Select(s => s.State));

    /// <inheritdoc cref="Aggregate(IEnumerable{SessionState})"/>
    public static string Aggregate(IEnumerable<string> sessionStates)
    {
        var states = sessionStates.ToHashSet(StringComparer.Ordinal);
        return states.Contains("waiting") ? "waiting" : states.Contains("running") ? "running" : "idle";
    }

    private static string PathOf(Workshop workshop, string sessionId)
    {
        // A session id names a file; anything else than letters, digits, and dashes is replaced.
        var safe = new string(sessionId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        return Path.Combine(Folder(workshop), safe + ".json");
    }

    private static SessionState? TryLoad(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<SessionState>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
