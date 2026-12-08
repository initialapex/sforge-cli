using System.Text.Json;
using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Config;
using Sforge.Core.Setup;
using Sforge.Core.Versioning;

namespace Sforge.Core.Tests;

/// <summary>sforge version check on the release package script, and setup's proposal of it.</summary>
public sealed class PackageCheckTests : IDisposable
{
    private const string BundledLine = "sforge-script: New-ReleasePackage.ps1 1.2.0";
    private const string EspIdfCMake = "cmake_minimum_required(VERSION 3.16)\ninclude($ENV{IDF_PATH}/tools/cmake/project.cmake)\nproject(demo)\n";

    // A project's copy of the script has its package.psd1 beside it; without one it is only a template.
    private static readonly (string File, string Content) Psd1 = ("tools/package.psd1", "@{ Name = 'App' }\n");

    private readonly List<TempRepo> _repos = [];
    private readonly string _bundled = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "package");

    public PackageCheckTests()
    {
        Directory.CreateDirectory(_bundled);
        File.WriteAllText(Path.Combine(_bundled, "New-ReleasePackage.ps1"), Script(BundledLine, "package body"));
    }

    public void Dispose()
    {
        foreach (var repo in _repos)
        {
            repo.Dispose();
        }

        Directory.Delete(Path.GetDirectoryName(_bundled)!, recursive: true);
    }

    private static string Script(string versionLine, string body) => $"# {versionLine}\n{body}\n";

    private TempRepo Repo(params (string File, string Content)[] files)
    {
        var repo = new TempRepo();
        _repos.Add(repo);
        foreach (var (file, content) in files)
        {
            var path = Path.Combine(repo.Root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        repo.Git.Run("add", "-A");
        repo.Git.Run("commit", "-q", "--allow-empty", "-m", "files");
        return repo;
    }

    private JsonNode Package(TempRepo repo, bool withBundled = true)
    {
        var stdout = new StringWriter();
        string[] args = withBundled
            ? ["version", "check", "--package-scripts", _bundled, "--json"]
            : ["version", "check", "--json"];
        var code = Program.Run(args, new StringReader(string.Empty), stdout, new StringWriter(), repo.Root);
        Assert.Equal(0, code);
        return JsonNode.Parse(stdout.ToString())!["data"]!["package"]!;
    }

    private static string State(JsonNode package) => package["state"]!.GetValue<string>();

    private List<string> Warnings(TempRepo repo) =>
        VersionCheck.Warnings(VersionCheck.Inspect(repo.Root, SforgeConfig.Locate(repo.Root), null, _bundled)).ToList();

    [Fact]
    [Trait("AC", "version.package-state")]
    public void NoCopy_IsNone()
    {
        var package = Package(Repo());

        Assert.Equal("none", State(package));
        Assert.Null(package["path"]);
    }

    [Fact]
    [Trait("AC", "version.package-state")]
    public void ACopy_IsComparedByVersionAndContent()
    {
        var current = Repo(("tools/New-ReleasePackage.ps1", Script(BundledLine, "package body")), Psd1);
        var package = Package(current);
        Assert.Equal("current", State(package));
        Assert.Equal("tools/New-ReleasePackage.ps1", package["path"]!.GetValue<string>());
        Assert.Equal("1.2.0", package["copyVersion"]!.GetValue<string>());
        Assert.Equal("1.2.0", package["bundledVersion"]!.GetValue<string>());
        Assert.Empty(Warnings(current));

        var older = Repo(("tools/New-ReleasePackage.ps1", Script("ss-build-script: New-ReleasePackage 1.1.0", "old body")), Psd1);
        Assert.Equal("older", State(Package(older)));
        Assert.Contains(Warnings(older), w => w.Contains("New-ReleasePackage.ps1 is older", StringComparison.Ordinal));

        var newer = Repo(("tools/New-ReleasePackage.ps1", Script("sforge-script: New-ReleasePackage.ps1 1.3.0", "new body")), Psd1);
        Assert.Equal("newer", State(Package(newer)));

        var modified = Repo(("tools/New-ReleasePackage.ps1", Script(BundledLine, "changed body")), Psd1);
        Assert.Equal("modified", State(Package(modified)));
        Assert.Contains(Warnings(modified), w => w.Contains("New-ReleasePackage.ps1 was changed", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("AC", "version.package-state")]
    public void ACopyWithoutTheBundledScript_IsUnchecked()
    {
        var repo = Repo(("tools/New-ReleasePackage.ps1", Script(BundledLine, "package body")), Psd1);

        Assert.Equal("unchecked", State(Package(repo, withBundled: false)));
    }

    [Fact]
    [Trait("AC", "release.package-template-skipped")]
    public void AScriptWithoutPackagePsd1_IsATemplate_NotACopy()
    {
        const string Template = "skills/release-package/scripts/New-ReleasePackage.ps1";
        var template = Package(Repo((Template, Script(BundledLine, "package body"))));
        Assert.Equal("none", State(template));
        Assert.Null(template["path"]);

        var both = Package(Repo((Template, Script(BundledLine, "package body")), ("tools/New-ReleasePackage.ps1", Script(BundledLine, "package body")), Psd1));
        Assert.Equal("current", State(both));
        Assert.Equal("tools/New-ReleasePackage.ps1", both["path"]!.GetValue<string>());
    }

    [Theory]
    [Trait("AC", "version.package-propose")]
    [InlineData("App/App.csproj", "<Project />")]
    [InlineData("CMakeLists.txt", EspIdfCMake)]
    public void AProductWithoutAPackage_GetsTheProposal(string file, string content)
    {
        var repo = Repo((file, content));

        Assert.Equal("release-package", Package(repo)["propose"]!.GetValue<string>());
        Assert.Contains(Warnings(repo), w => w.Contains("release-package", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("AC", "version.package-propose")]
    [InlineData("fw.uvprojx", "<Project />", null)]
    [InlineData("tests/X.Tests/X.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>", null)]
    [InlineData("README.md", "# plain\n", null)]
    [InlineData("App/App.csproj", "<Project />", "{ \"version\": 1, \"packageCommand\": \"tools\\\\pack.cmd\" }")]
    public void OtherRepositories_GetNoProposal(string file, string content, string? settings)
    {
        var files = settings is null ? new[] { (file, content) } : [(file, content), (".sforge.json", settings)];
        var repo = Repo(files);

        Assert.Null(Package(repo)["propose"]);
        Assert.DoesNotContain(Warnings(repo), w => w.Contains("release-package", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("AC", "version.package-propose")]
    public void ACopiedScript_GetsNoProposal()
    {
        var repo = Repo(("App/App.csproj", "<Project />"), ("tools/New-ReleasePackage.ps1", Script(BundledLine, "package body")), Psd1);

        Assert.Null(Package(repo)["propose"]);
    }

    [Fact]
    [Trait("AC", "setup.propose-package")]
    public void Setup_ProposesThePackageScriptForAProduct()
    {
        using var repo = new TempRepo();
        Directory.CreateDirectory(Path.Combine(repo.Root, "App"));
        repo.Commit(repo.Git, "App/App.csproj", "<Project />", "app");

        var outcome = SetupService.Run(new SetupOptions(repo.Root, @"C:\tools\sforge.exe", false, () => null, new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)));

        var versioning = JsonNode.Parse(JsonSerializer.Serialize(outcome.Data))!["versioning"]!;
        Assert.Equal("release-package", versioning["Package"]!["Propose"]!.GetValue<string>());
        Assert.Contains("release-package", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("AC", "cli.help-release-package")]
    public void Help_NamesReleasePackageAndThePackageScriptsOption()
    {
        var stdout = new StringWriter();
        var code = Program.Run(["help"], new StringReader(string.Empty), stdout, new StringWriter(), Environment.CurrentDirectory);

        Assert.Equal(0, code);
        Assert.Contains("package [--version X.Y.Z]", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("--package-scripts", stdout.ToString(), StringComparison.Ordinal);
    }
}
