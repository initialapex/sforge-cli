namespace Sforge.Core.Tasks;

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

/// <summary>Per-session state files (session-state).</summary>
public static class SessionStates
{
    public const string FolderName = "sessions";

    public static string Folder(Workshop workshop) => Path.Combine(workshop.LocalFolder, FolderName);

    /// <summary>Writes the session's state; <paramref name="turnEnded"/> counts a finished turn.</summary>
    public static void Write(Workshop workshop, string sessionId, string role, AgentState state, DateTimeOffset now, bool turnEnded) =>
        throw new NotImplementedException();

    public static IReadOnlyList<SessionState> LoadAll(Workshop workshop) => throw new NotImplementedException();

    /// <summary>waiting if any session waits, else running if any runs, else idle.</summary>
    public static string Aggregate(IEnumerable<SessionState> sessions) => throw new NotImplementedException();
}
