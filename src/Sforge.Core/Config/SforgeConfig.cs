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
    /// developer-language: the language the agent uses with the developer (replies, questions, reports, and the
    /// prose of the req file), for example <c>zh-TW</c>; the session rules name it as written. Empty or blank: no rule.
    /// </summary>
    public string? DeveloperLanguage { get; set; }

    /// <summary>
    /// Command that runs the tests of one acceptance case, with <c>{case}</c> (the id) or <c>{case_c}</c>
    /// (the id as a C name). Empty: <c>dotnet test --filter</c> for C# tests; C tests then need this setting.
    /// </summary>
    public string? TestCommand { get; set; }

    /// <summary>
    /// archive-root: the folder that holds the task archives, relative to the main checkout or absolute, with
    /// <c>%NAME%</c> environment variables. Empty: <c>.sforge/archive</c> in the main checkout.
    /// </summary>
    public string? ArchiveRoot { get; set; }

    /// <summary>
    /// Globs (relative to the repository root; <c>**</c>, <c>*</c>, <c>?</c>; a folder covers its files) of the test
    /// code that the test lock reads. Empty: C# files of test projects, and path segments containing "test"
    /// outside every project folder (<see cref="Locking.TestScope"/>).
    /// </summary>
    public List<string>? TestPaths { get; set; }

    /// <summary>
    /// Files whose top-level <c>"version"</c> value the release flow sets to the new version, for example
    /// <c>.claude-plugin/plugin.json</c> or <c>package.json</c> (relative to the repository root).
    /// </summary>
    public List<string> VersionFiles { get; set; } = [];

    /// <summary>
    /// Command that writes the release packages and prints each as <c>Package: &lt;path&gt;</c>, run through cmd.exe with
    /// <c>SFORGE_VERSION</c> set: by <c>release finish</c> in the root of a clean checkout of the tag, by
    /// <c>release package</c> in the worktree root. Empty: the tracked <c>New-ReleasePackage.ps1</c> that has its
    /// <c>package.psd1</c> beside it, if any.
    /// </summary>
    public string? PackageCommand { get; set; }

    /// <summary>The changelog the release flow writes the new section into.</summary>
    public string Changelog { get; set; } = "CHANGELOG.md";

    /// <summary>
    /// False: the release commands refuse every pre-release version (alpha, beta, rc, X.Y.Z-suffix), for a repository
    /// that releases only final versions. Empty: pre-releases are allowed.
    /// </summary>
    public bool? PreReleases { get; set; }

    /// <summary>True unless <see cref="PreReleases"/> is false.</summary>
    [JsonIgnore]
    public bool AllowsPreReleases => PreReleases ?? true;

    /// <summary>Meeting roles: who may be invited without asking, and the project's role definitions (roles-config).</summary>
    public Meeting.RolesSettings? Roles { get; set; }

    /// <summary>Branches that need developer confirmation before a push (T0-2, W-07b).</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ProtectedBranches => [BaseBranch, MainBranch];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,

        // The file is committed; the same line endings on every machine keep diffs clean.
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,

        // With duplicates allowed the last key wins silently, so a second "preReleases" hid the first (710541d).
        AllowDuplicateProperties = false,
    };

    public static string PathFor(string repoRoot) => Path.Combine(repoRoot, FileName);

    public static bool Exists(string repoRoot) => File.Exists(PathFor(repoRoot));

    /// <summary>Loads the configuration, or returns the defaults when the file does not exist.</summary>
    public static SforgeConfig Load(string repoRoot)
    {
        var path = PathFor(repoRoot);
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : new SforgeConfig();
    }

    /// <summary>
    /// The worktree of the setup workshop (<c>chore/sforge-setup</c>) that holds a <c>.sforge.json</c> waiting
    /// for its merge request, or null.
    /// </summary>
    public static string? SetupWorkshop(string mainRoot)
    {
        var folder = Path.Combine(mainRoot, new SforgeConfig().WorktreeRoot.Replace('/', Path.DirectorySeparatorChar));
        return Directory.Exists(folder)
            ? Directory.EnumerateDirectories(folder, "*-sforge-setup").FirstOrDefault(Exists)
            : null;
    }

    /// <summary>True when the repository is set up, or its setup is waiting in the setup workshop.</summary>
    public static bool IsSetUp(string mainRoot) => FindText(mainRoot) is not null;

    /// <summary>
    /// The settings of the repository. The main checkout may sit on main, which gets the file only with a
    /// release, so the file is looked up in this order: the main checkout, the base branch in git (local,
    /// then remote), the pending setup workshop. Without any, the defaults.
    /// </summary>
    public static SforgeConfig Locate(string mainRoot) =>
        FindText(mainRoot) is { } text ? Parse(text) : new SforgeConfig();

    /// <summary>
    /// The settings that apply where a command runs: inside a task or release worktree, the file that its branch
    /// commits comes first, so the branch is checked with its own settings; then as <see cref="Locate(string)"/>.
    /// </summary>
    public static SforgeConfig Locate(Repo.RepoLocation location) =>
        location.IsLinkedWorktree && Exists(location.WorktreeTop)
            ? Parse(File.ReadAllText(PathFor(location.WorktreeTop)))
            : Locate(location.MainRoot);

    /// <summary>True when the file is in the main checkout or on the base branch (the setup is merged).</summary>
    public static bool InRepository(string mainRoot) => RepositoryText(mainRoot) is not null;

    private static string? RepositoryText(string mainRoot)
    {
        if (Exists(mainRoot))
        {
            return File.ReadAllText(PathFor(mainRoot));
        }

        var defaults = new SforgeConfig();
        var git = new Git.GitRunner(mainRoot);
        foreach (var reference in new[] { defaults.BaseBranch, $"{defaults.Remote}/{defaults.BaseBranch}" })
        {
            var shown = git.TryRun("show", $"{reference}:{FileName}");
            if (shown.Success)
            {
                return shown.StdOut;
            }
        }

        return null;
    }

    private static string? FindText(string mainRoot) =>
        RepositoryText(mainRoot) ?? (SetupWorkshop(mainRoot) is { } pending ? File.ReadAllText(PathFor(pending)) : null);

    /// <summary>Reads the settings from the text of a <c>.sforge.json</c>.</summary>
    public static SforgeConfig Parse(string text)
    {
        SforgeConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<SforgeConfig>(text, JsonOptions);
        }
        catch (JsonException e)
        {
            // The serializer names the key and the C# type, not the file; the CLI prints only this message.
            throw new JsonException($"{FileName}: {e.Message}", e.Path, e.LineNumber, e.BytePositionInLine, e);
        }

        if (config is null)
        {
            throw new InvalidDataException($"{FileName} is empty.");
        }

        if (config.Version > CurrentVersion)
        {
            throw new InvalidDataException(
                $"{FileName} has version {config.Version}; this sforge understands up to {CurrentVersion}. Update sforge.");
        }

        if (string.IsNullOrWhiteSpace(config.DeveloperLanguage))
        {
            config.DeveloperLanguage = null;
        }

        return config;
    }

    public void Save(string repoRoot) =>
        File.WriteAllText(PathFor(repoRoot), JsonSerializer.Serialize(this, JsonOptions) + "\n");
}
