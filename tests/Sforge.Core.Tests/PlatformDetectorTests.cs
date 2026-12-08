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
    [Trait("AC", "setup.bundled-glab")]
    public void GlabStatus_TriesPathFirst_ThenTheCopyNextToSforge()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sforge-glab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var sforge = Path.Combine(folder, "sforge.exe");
            var bundled = Path.Combine(folder, "glab.exe");
            File.WriteAllText(bundled, string.Empty);
            var tried = new List<string>();

            // glab on PATH answers: the bundled copy is not tried.
            Assert.Equal("from path", PlatformDetector.RunGlabStatus(sforge, f => { tried.Add(f); return f == "glab" ? "from path" : "bundled"; }));
            Assert.Equal(["glab"], tried);

            // Not on PATH: the copy next to sforge.exe answers.
            tried.Clear();
            Assert.Equal("bundled", PlatformDetector.RunGlabStatus(sforge, f => { tried.Add(f); return f == "glab" ? null : "bundled"; }));
            Assert.Equal(["glab", bundled], tried);

            // No copy next to sforge.exe, or no sforge.exe path: unknown.
            File.Delete(bundled);
            Assert.Null(PlatformDetector.RunGlabStatus(sforge, f => f == "glab" ? null : "bundled"));
            Assert.Null(PlatformDetector.RunGlabStatus(null, f => f == "glab" ? null : "bundled"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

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
