using Sforge.Core.Config;
using Sforge.Core.Setup;

namespace Sforge.Core.Tests;

public class PlatformDetectorTests
{
    // The shape of `glab auth status` output for a self-hosted instance (glab prints it to stderr).
    private const string GlabStatus =
        """
        git.company.example
          ✓ Logged in to git.company.example as scott (C:\Users\me\AppData\Roaming\glab-cli\config.yml)
          ✓ Git operations for git.company.example configured to use https protocol.
          ✓ API calls for git.company.example are made over https protocol.
        """;

    [Theory]
    [InlineData("https://github.com/acme/app.git", "github.com")]
    [InlineData("git@git.company.example:team/app.git", "git.company.example")]
    [InlineData("ssh://git@git.company.example:2222/team/app.git", "git.company.example")]
    [InlineData("https://user@GitLab.Example.com/team/app", "gitlab.example.com")]
    public void HostOf_ReadsEveryUrlForm(string url, string host) => Assert.Equal(host, PlatformDetector.HostOf(url));

    [Theory]
    [InlineData("https://github.com/acme/app.git", null, "github")]
    [InlineData("https://gitlab.com/acme/app.git", null, "gitlab")]
    [InlineData("git@git.company.example:team/app.git", GlabStatus, "gitlab")]
    [InlineData("git@git.company.example:team/app.git", null, "unknown")]
    [InlineData("git@git.other.example:team/app.git", GlabStatus, "unknown")]
    [InlineData(null, null, "none")]
    public void Detect_UsesTheHostAndGlabLogins(string? url, string? glab, string expected) =>
        Assert.Equal(expected, PlatformDetector.Detect(url, () => glab));

    [Fact]
    public void Setup_WarnsWhenThePlatformIsUnknown()
    {
        using var repo = new TempRepo();
        repo.Git.Run("remote", "add", "origin", "git@git.other.example:team/app.git");

        var outcome = SetupService.Run(new SetupOptions(repo.Root, null, false, () => GlabStatus));

        Assert.Equal("unknown", SforgeConfig.Locate(repo.Root).Platform);
        Assert.Contains("cannot tell whether git.other.example is GitHub or GitLab", outcome.Message);
    }

    [Fact]
    public void Setup_RecognizesASelfHostedGitLab()
    {
        using var repo = new TempRepo();
        repo.Git.Run("remote", "add", "origin", "git@git.company.example:team/app.git");

        SetupService.Run(new SetupOptions(repo.Root, null, false, () => GlabStatus));

        Assert.Equal("gitlab", SforgeConfig.Locate(repo.Root).Platform);
    }
}
