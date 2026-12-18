using System.Text.Json.Nodes;
using Sforge.Core.Hooks;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class SessionContextTests
{
    private static string? ContextText(string? json) =>
        json is null ? null : JsonNode.Parse(json)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();

    [Fact]
    public void NothingIsAdded_WhereSforgeIsNotSetUp()
    {
        using var repo = new TempRepo();
        Assert.Null(SessionContext.Build(repo.Root, null));
        Assert.Null(SessionContext.Build(null, null));
    }

    [Fact]
    public void CoreRulesAndUnfinishedWorkshops_AreAddedInTheMainCheckout()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        TaskService.Start(new StartOptions(repo.Root, "feat", "device-refresh", null, null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));

        var text = ContextText(SessionContext.Build(repo.Root, null))!;

        Assert.Contains("/sforge:forge", text);
        Assert.Contains("Class A", text);
        Assert.Contains("20261206-device-refresh (spec)", text);
    }

    [Fact]
    public void TheTaskIsNamed_InsideAWorkshop()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        TaskService.Start(new StartOptions(repo.Root, "fix", "crash", "Crash on start", null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "20261206-crash");

        var text = ContextText(SessionContext.Build(worktree, null))!;

        Assert.Contains("inside the workshop 20261206-crash (fix, phase: spec)", text);
        Assert.Contains("Crash on start", text);
        Assert.Contains(new Workshop(worktree).ReqPath, text);
    }

    [Fact]
    public void TheExecutablePath_IsRefreshedAfterAPluginUpdate()
    {
        using var repo = new TempRepo();
        SetupService.Run(new SetupOptions(repo.Root, @"C:\cache\sforge\1.0\tools\sforge.exe", false));

        SessionContext.Build(repo.Root, @"C:\cache\sforge\1.1\tools\sforge.exe");

        Assert.Equal("C:/cache/sforge/1.1/tools/sforge.exe", repo.Git.Run("config", "--local", "sforge.exe").Output);
    }

    private const string LessonsRule = "- When the developer corrects you";

    /// <summary>The rule lines that the acceptance case session-context.language-rule names.</summary>
    private static string[] LanguageRuleLines(string language) =>
    [
        $"- Developer language: {language} (\"developerLanguage\" in .sforge.json). This holds even when the brief, the skills, tool output, or a subagent's report are in English.",
        $"  - In {language}: every reply, question, AskUserQuestion question and option, and report to the developer, and the prose of Goal, Decisions, and Acceptance in the req file.",
        "  - In English: ids, field names, AutomationIds, and code names.",
        "  - By the repository's rules: code, comments, commits, PRs, and the feature map.",
    ];

    private static string[] Lines(string text) => text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

    /// <summary>Commits extra members of <c>.sforge.json</c> on develop, as a team would, and returns to main.</summary>
    private static void Settings(TempRepo repo, string members)
    {
        repo.Git.Run("checkout", "-q", "develop");
        var path = Path.Combine(repo.Root, ".sforge.json");
        var text = File.ReadAllText(path).Replace("\"version\": 1,", "\"version\": 1,\n  " + members + ",");
        repo.Commit(repo.Git, ".sforge.json", text, "chore: settings");
        repo.Git.Run("checkout", "-q", "main");
    }

    private static void AssertLanguageRuleFollowsTheLessonsRule(string text, string language)
    {
        var lines = Lines(text);
        var lessons = Array.FindIndex(lines, l => l.StartsWith(LessonsRule, StringComparison.Ordinal));
        Assert.True(lessons >= 0, text);
        Assert.Equal(LanguageRuleLines(language), lines.Skip(lessons + 1).Take(4).ToArray());
    }

    [Fact]
    [Trait("AC", "session-context.language-rule")]
    public void TheLanguageRule_IsAddedInTheMainCheckout_WhenADeveloperLanguageIsSet()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        Settings(repo, "\"developerLanguage\": \"zh-TW\"");

        var text = ContextText(SessionContext.Build(repo.Root, null))!;

        AssertLanguageRuleFollowsTheLessonsRule(text, "zh-TW");
    }

    [Fact]
    [Trait("AC", "session-context.language-rule")]
    public void TheLanguageRule_IsAddedInsideAWorkshop_WhenADeveloperLanguageIsSet()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        Settings(repo, "\"developerLanguage\": \"zh-TW\"");
        TaskService.Start(new StartOptions(repo.Root, "fix", "crash", "Crash on start", null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "20261206-crash");

        var text = ContextText(SessionContext.Build(worktree, null))!;

        AssertLanguageRuleFollowsTheLessonsRule(text, "zh-TW");
        Assert.Contains("inside the workshop 20261206-crash", text);
    }

    [Fact]
    [Trait("AC", "session-context.no-language-rule")]
    public void NoLanguageRule_IsAdded_WithoutADeveloperLanguage()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();

        var text = ContextText(SessionContext.Build(repo.Root, null));

        Assert.NotNull(text);
        Assert.Contains("/sforge:forge", text);
        Assert.DoesNotContain("Developer language", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "session-context.no-language-rule")]
    public void NoLanguageRule_IsAdded_WhenTheDeveloperLanguageIsEmpty()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        Settings(repo, "\"developerLanguage\": \"\"");

        var text = ContextText(SessionContext.Build(repo.Root, null));

        Assert.NotNull(text);
        Assert.Contains("/sforge:forge", text);
        Assert.DoesNotContain("Developer language", text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "session-context.config-error")]
    public void TheCoreRulesStay_AndTheErrorIsNamed_WhenTheSettingsCannotBeRead()
    {
        using var repo = new TempRepo();
        repo.SetUpSforge();
        Settings(repo, "\"developerLanguage\": \"zh-TW\",\n  \"developerLanguage\": \"ja\"");

        var text = ContextText(SessionContext.Build(repo.Root, null));

        Assert.NotNull(text);
        Assert.Contains("/sforge:forge", text);
        var error = Assert.Single(Lines(text), l => l.StartsWith("- The developer language could not be read: ", StringComparison.Ordinal));
        Assert.Contains("developerLanguage", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Developer language:", text, StringComparison.Ordinal);
    }
}
