using System.Text.Json;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tasks;

/// <summary>
/// What claude itself says about its sessions (<c>claude agents --json</c>). The session files keep <c>running</c> or
/// <c>waiting</c> when no hook wrote the end of a turn: an interrupt, a killed claude, a session that left the folder.
/// </summary>
/// <param name="runner">Starts claude.</param>
/// <param name="configFolder">The value of <c>CLAUDE_CONFIG_DIR</c>, or null for claude's default folder.</param>
/// <param name="homeFolder">The user's home folder, which holds the default config folder.</param>
public sealed class ClaudeSessions(IProcessRunner runner, string? configFolder, string homeFolder)
{
    public const string ConfigVariable = "CLAUDE_CONFIG_DIR";

    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(3);

    /// <summary>The workshops with the real state of each session; the files stay as they are.</summary>
    public IReadOnlyList<WorkshopInfo> WithRealStates(IReadOnlyList<WorkshopInfo> workshops)
    {
        if (!workshops.Any(w => w.Sessions.Any(IsActive)) || AskClaude() is not { } listed)
        {
            return workshops;
        }

        return workshops.Select(w =>
        {
            var sessions = w.Sessions.Select(s => IsActive(s) ? s with { State = RealState(s, listed) } : s).ToList();
            return w with { State = SessionStates.Aggregate(sessions.Select(s => s.State)), Sessions = sessions };
        }).ToList();
    }

    private static bool IsActive(WorkshopSession session) => session.State is "running" or "waiting";

    /// <summary>The statuses claude lists for each session id, or null without a usable answer.</summary>
    private ILookup<string, string?>? AskClaude()
    {
        // The runner removes the variables of a surrounding Claude Code session, so the config folder is passed on.
        var environment = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(configFolder))
        {
            environment[ConfigVariable] = configFolder;
        }

        var result = runner.Run(new ProcessSpec("claude", ["agents", "--json"], environment, homeFolder), AnswerLimit);
        if (result.ExitCode != 0 || result.TimedOut)
        {
            return null;
        }

        try
        {
            var output = result.Output.Where(line => !line.StartsWith("stderr: ", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(string.Join("\n", output));
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray()
                    .Select(s => (Id: TextOf(s, "sessionId"), Status: TextOf(s, "status")))
                    .ToLookup(s => s.Id ?? string.Empty, s => s.Status, StringComparer.Ordinal)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TextOf(JsonElement session, string field) =>
        session.ValueKind == JsonValueKind.Object && session.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private string RealState(WorkshopSession session, ILookup<string, string?> listed)
    {
        // A damaged file may hold no id, which says nothing about a session.
        if (string.IsNullOrEmpty(session.Id))
        {
            return session.State;
        }

        // A conversation resumed in a second terminal is listed twice with the same id.
        var statuses = listed[session.Id].ToList();
        if (statuses.Count == 0)
        {
            // Claude lists only the sessions of its config folder: without a transcript there, it does not know this one.
            return HasTranscript(session.Id) ? "idle" : session.State;
        }

        return statuses.Contains("waiting") ? "waiting"
            : statuses.Contains("busy") ? "running"
            : statuses.All(s => s == "idle") ? "idle"
            : session.State;
    }

    private bool HasTranscript(string sessionId)
    {
        var config = string.IsNullOrEmpty(configFolder) ? Path.Combine(homeFolder, ".claude") : configFolder;
        try
        {
            return Directory.EnumerateDirectories(Path.Combine(config, "projects"))
                .Any(project => File.Exists(Path.Combine(project, sessionId + ".jsonl")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
