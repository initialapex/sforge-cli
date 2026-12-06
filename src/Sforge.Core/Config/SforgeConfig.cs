using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sforge.Core.Config;

/// <summary>
/// Per-repository settings stored in <c>.sforge.json</c> at the repository root.
/// The file is committed so the whole team shares it.
/// </summary>
public sealed class SforgeConfig
{
    public const string FileName = ".sforge.json";
    public const int CurrentVersion = 1;

    /// <summary>Format version of this file (A-12: every contract file carries a version).</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>Branch that task branches start from and merge back into (W-02).</summary>
    public string BaseBranch { get; set; } = "develop";

    /// <summary>Branch that holds released versions (Git Flow).</summary>
    public string MainBranch { get; set; } = "main";

    /// <summary>Remote used for fetch and push.</summary>
    public string Remote { get; set; } = "origin";

    /// <summary>Hosting platform: github, gitlab, or none (W-08b, W-08d).</summary>
    public string Platform { get; set; } = "none";

    /// <summary>Folder, relative to the repository root, that holds task worktrees (W-07).</summary>
    public string WorktreeRoot { get; set; } = ".claude/worktrees";

    /// <summary>Programming languages of the repository, used by later checks (lock check, AutomationId).</summary>
    public List<string> Languages { get; set; } = [];

    /// <summary>
    /// Command that runs the tests of one acceptance case, with <c>{case}</c> (the id) or <c>{case_c}</c>
    /// (the id as a C name). Empty: <c>dotnet test --filter</c> for C# tests; C tests then need this setting.
    /// </summary>
    public string? TestCommand { get; set; }

    /// <summary>Branches that need developer confirmation before a push (T0-2, W-07b).</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ProtectedBranches => [BaseBranch, MainBranch];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string PathFor(string repoRoot) => Path.Combine(repoRoot, FileName);

    public static bool Exists(string repoRoot) => File.Exists(PathFor(repoRoot));

    /// <summary>Loads the configuration, or returns the defaults when the file does not exist.</summary>
    public static SforgeConfig Load(string repoRoot)
    {
        var path = PathFor(repoRoot);
        if (!File.Exists(path))
        {
            return new SforgeConfig();
        }

        var config = JsonSerializer.Deserialize<SforgeConfig>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidDataException($"{FileName} is empty.");
        if (config.Version > CurrentVersion)
        {
            throw new InvalidDataException(
                $"{FileName} has version {config.Version}; this sforge understands up to {CurrentVersion}. Update sforge.");
        }

        return config;
    }

    public void Save(string repoRoot) =>
        File.WriteAllText(PathFor(repoRoot), JsonSerializer.Serialize(this, JsonOptions) + "\n");
}
