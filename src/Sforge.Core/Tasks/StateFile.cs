using System.Text.Json;

namespace Sforge.Core.Tasks;

/// <summary>Agent activity in a workshop, written by hooks so that the app sees it (APP-04).</summary>
public enum AgentState
{
    Idle,
    Running,
    Waiting,
}

/// <summary>The state file of a workshop: <c>.sforge/state.json</c>, never committed.</summary>
public sealed class StateFile
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public string State { get; set; } = "idle";

    public DateTimeOffset UpdatedAt { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static string ToKey(AgentState state) => state.ToString().ToLowerInvariant();

    public static bool TryParseState(string? text, out AgentState state) =>
        Enum.TryParse(text, ignoreCase: true, out state) && Enum.IsDefined(state);

    public static StateFile? TryLoad(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StateFile>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the state through a temporary file so a reader never sees half a file.</summary>
    public static void Write(string path, AgentState state, DateTimeOffset now)
    {
        var file = new StateFile { State = ToKey(state), UpdatedAt = now };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(file, JsonOptions) + "\n");
        File.Move(temp, path, overwrite: true);
    }
}
