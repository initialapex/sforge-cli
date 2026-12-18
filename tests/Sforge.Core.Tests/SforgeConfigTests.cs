using Sforge.Core.Config;

namespace Sforge.Core.Tests;

/// <summary>Reading <c>.sforge.json</c>.</summary>
public class SforgeConfigTests
{
    /// <summary>
    /// The file the <c>ReleaseNoPreTests.Settings</c> helper wrote before 710541d: the setup file, then
    /// <c>Settings("preReleases": true)</c>, then the guard's <c>Settings("preReleases": false)</c>, each inserted after
    /// <c>"version"</c>. The last key won, so the guard read true.
    /// </summary>
    private const string DuplicatePreReleases = """
        {
          "version": 1,
          "preReleases": false,
          "preReleases": true,
          "baseBranch": "develop",
          "mainBranch": "main",
          "remote": "origin",
          "platform": "none",
          "worktreeRoot": ".claude/worktrees",
          "languages": [],
          "versionFiles": [],
          "changelog": "CHANGELOG.md"
        }
        """;

    [Fact]
    [Trait("AC", "config.duplicate-key")]
    public void Parse_ADuplicateKey_IsAnErrorThatNamesTheKey()
    {
        var error = Record.Exception(() => SforgeConfig.Parse(DuplicatePreReleases));

        Assert.NotNull(error);
        Assert.Contains("preReleases", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "config.duplicate-key-file")]
    public void Parse_ADuplicateKey_NamesTheFileAndTheKey()
    {
        var error = Record.Exception(() => SforgeConfig.Parse(DuplicatePreReleases));

        Assert.NotNull(error);
        Assert.Contains(".sforge.json", error.Message, StringComparison.Ordinal);
        Assert.Contains("preReleases", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "config.developer-language")]
    public void Parse_ReadsTheDeveloperLanguage()
    {
        var config = SforgeConfig.Parse("""{ "version": 1, "developerLanguage": "zh-TW" }""");

        Assert.Equal("zh-TW", config.DeveloperLanguage);
    }

    [Fact]
    [Trait("AC", "config.developer-language")]
    public void Parse_WithoutTheKey_HasNoDeveloperLanguage()
    {
        var config = SforgeConfig.Parse("""{ "version": 1 }""");

        Assert.Null(config.DeveloperLanguage);
    }

    [Theory]
    [Trait("AC", "config.developer-language")]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_ABlankDeveloperLanguage_CountsAsNotSet(string value)
    {
        var config = SforgeConfig.Parse($$"""{ "version": 1, "developerLanguage": "{{value}}" }""");

        Assert.Null(config.DeveloperLanguage);
    }
}
