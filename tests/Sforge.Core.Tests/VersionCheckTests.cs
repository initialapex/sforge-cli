using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Config;
using Sforge.Core.Versioning;

namespace Sforge.Core.Tests;

/// <summary>sforge version check: toolchains, version source, and copied generator scripts.</summary>
public sealed class VersionCheckTests : IDisposable
{
    private readonly List<TempRepo> _repos = [];
    private readonly string _bundled = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "bundled");

    public VersionCheckTests()
    {
        Directory.CreateDirectory(_bundled);
        File.WriteAllText(Path.Combine(_bundled, "Update-GitVersion.ps1"), Script("sforge-script: Update-GitVersion 1.2.0", "body"));
        File.WriteAllText(Path.Combine(_bundled, "GitVersion.targets"), Script("sforge-script: GitVersion.targets 1.2.0", "targets"));
        File.WriteAllText(Path.Combine(_bundled, "GitVersion.cmake"), Script("sforge-script: GitVersion.cmake 1.2.0", "cmake"));
    }

    public void Dispose()
    {
        foreach (var repo in _repos)
        {
            repo.Dispose();
        }

        Directory.Delete(Path.GetDirectoryName(_bundled)!, recursive: true);
    }

    internal static string Script(string versionLine, string body) => $"# {versionLine}\n{body}\n";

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

    private static JsonNode CheckJson(string root, string? scripts)
    {
        var stdout = new StringWriter();
        var args = scripts is null ? new[] { "version", "check", "--json" } : ["version", "check", "--scripts", scripts, "--json"];
        var code = Program.Run(args, new StringReader(string.Empty), stdout, new StringWriter(), root);
        Assert.Equal(0, code);
        return JsonNode.Parse(stdout.ToString())!["data"]!;
    }

    private static string[] Toolchains(JsonNode data) => data["toolchains"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    [Theory]
    [Trait("AC", "version.detect-toolchains")]
    [InlineData("App/App.csproj", "<Project />", "msbuild")]
    [InlineData("Driver/Driver.vcxproj", "<Project />", "msbuild")]
    [InlineData("CMakeLists.txt", "cmake_minimum_required(VERSION 3.16)\ninclude($ENV{IDF_PATH}/tools/cmake/project.cmake)\nproject(demo)\n", "esp-idf")]
    [InlineData("fw.uvprojx", "<Project />", "firmware")]
    [InlineData("board.ioc", "Mcu.Family=STM32F4\n", "firmware")]
    [InlineData("fw.ewp", "<project />", "firmware")]
    [InlineData("prj.conf", "CONFIG_GPIO=y\n", "firmware")]
    public void Toolchains_AreDetectedFromTrackedFiles(string file, string content, string expected)
    {
        var repo = Repo((file, content));
        Assert.Equal([expected], Toolchains(CheckJson(repo.Root, null)));
    }

    [Fact]
    [Trait("AC", "version.detect-toolchains")]
    public void Toolchains_AreEmptyForAPlainRepository()
    {
        var repo = Repo();
        Assert.Empty(Toolchains(CheckJson(repo.Root, null)));
    }

    [Fact]
    [Trait("AC", "version.detect-toolchains")]
    public void APlainCMakeProject_IsNotEspIdf()
    {
        var repo = Repo(("CMakeLists.txt", "project(tool C)\nadd_executable(tool main.c)\n"));
        Assert.DoesNotContain("esp-idf", Toolchains(CheckJson(repo.Root, null)));
    }

    [Fact]
    [Trait("AC", "version.detect-source")]
    public void Source_IsGitVersionFilesOrNone()
    {
        var generator = Repo(("tools/Update-GitVersion.ps1", Script("ss-build-script: Update-GitVersion 1.1.0", "x")));
        Assert.Equal("git-version", CheckJson(generator.Root, null)["source"]!.GetValue<string>());

        var files = Repo(("plugin.json", "{ \"version\": \"1.0.0\" }"),
            (".sforge.json", "{ \"version\": 1, \"versionFiles\": [\"plugin.json\"] }"));
        Assert.Equal("files", CheckJson(files.Root, null)["source"]!.GetValue<string>());

        var none = Repo(("App/App.csproj", "<Project />"));
        Assert.Equal("none", CheckJson(none.Root, null)["source"]!.GetValue<string>());
    }

    private const string XunitProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>"
        + "<PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.14.1\" />"
        + "<PackageReference Include=\"xunit\" Version=\"2.9.3\" />"
        + "</ItemGroup></Project>";

    [Fact]
    [Trait("AC", "version.plugin-layout")]
    public void ThePluginLayout_HasNoToolchainAndItsVersionInFiles()
    {
        var repo = Repo(
            (".sforge.json", "{ \"version\": 1, \"versionFiles\": [\".claude-plugin/plugin.json\"] }"),
            (".claude-plugin/plugin.json", "{ \"version\": \"0.1.0\" }"),
            ("skills/git-version/scripts/Update-GitVersion.ps1", Script("sforge-script: Update-GitVersion 1.2.0", "body")),
            ("skills/git-version/scripts/GitVersion.targets", Script("sforge-script: GitVersion.targets 1.2.0", "targets")),
            ("skills/git-version/scripts/GitVersion.cmake", Script("sforge-script: GitVersion.cmake 1.2.0", "cmake")),
            ("tests/X.Tests/X.Tests.csproj", XunitProject));

        var data = CheckJson(repo.Root, _bundled);

        Assert.Empty(Toolchains(data));
        Assert.Equal("files", data["source"]!.GetValue<string>());
        Assert.Null(data["propose"]);

        // The shipped scripts are still compared with the bundled ones; they match, so nothing is to do.
        var scripts = data["scripts"]!.AsArray();
        Assert.Equal(3, scripts.Count);
        Assert.All(scripts, s => Assert.Equal("current", s!["state"]!.GetValue<string>()));
        Assert.Empty(VersionCheck.Warnings(VersionCheck.Inspect(repo.Root, SforgeConfig.Locate(repo.Root), _bundled)));
    }

    [Theory]
    [Trait("AC", "version.test-projects")]
    [InlineData("tests/X.Tests/X.Tests.csproj", XunitProject)]
    [InlineData("tests/X.Tests/X.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>")]
    [InlineData("Checks/Checks.csproj", "<Project Sdk=\"MSTest.Sdk/3.6.0\"></Project>")]
    [InlineData("Specs/Specs.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"NUnit\" Version=\"4.2.2\" /></ItemGroup></Project>")]
    public void ATestProjectAlone_IsNoToolchain(string file, string content)
    {
        var repo = Repo((file, content));

        var data = CheckJson(repo.Root, null);

        Assert.Empty(Toolchains(data));
        Assert.Equal("none", data["source"]!.GetValue<string>());
        Assert.Null(data["propose"]);
    }

    [Fact]
    [Trait("AC", "version.test-projects")]
    public void ATestFrameworkInDirectoryBuildProps_MakesTheProjectsBelowTestProjects()
    {
        var repo = Repo(
            ("tests/Directory.Build.props", "<Project><ItemGroup><PackageReference Include=\"xunit.v3\" Version=\"3.0.0\" /></ItemGroup></Project>"),
            ("tests/A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"));

        Assert.Empty(Toolchains(CheckJson(repo.Root, null)));
    }

    [Fact]
    [Trait("AC", "version.test-projects")]
    public void ATestProjectNextToAnApplication_StillFindsMsbuild()
    {
        var withApp = Repo(("tests/X.Tests/X.Tests.csproj", XunitProject), ("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"));
        var data = CheckJson(withApp.Root, null);
        Assert.Equal(["msbuild"], Toolchains(data));
        Assert.Equal("git-version", data["propose"]!.GetValue<string>());

        var generator = Repo(("tools/Update-GitVersion.ps1", Script("sforge-script: Update-GitVersion 1.2.0", "body")),
            ("Driver/Driver.vcxproj", "<Project />"));
        var generatorData = CheckJson(generator.Root, null);
        Assert.Equal(["msbuild"], Toolchains(generatorData));
        Assert.Equal("git-version", generatorData["source"]!.GetValue<string>());
    }

    private Dictionary<string, string> States(TempRepo repo) =>
        VersionCheck.Inspect(repo.Root, SforgeConfig.Locate(repo.Root), _bundled).Scripts.ToDictionary(s => s.Name, s => s.State);

    [Fact]
    [Trait("AC", "version.script-state")]
    public void Scripts_AreComparedByVersionAndContent()
    {
        var targetsCurrent = ("tools/GitVersion.targets", Script("sforge-script: GitVersion.targets 1.2.0", "targets"));

        var older = Repo(("tools/Update-GitVersion.ps1", Script("ss-build-script: Update-GitVersion 1.1.0", "old body")), targetsCurrent);
        Assert.Equal("older", States(older)["Update-GitVersion.ps1"]);
        Assert.Equal("current", States(older)["GitVersion.targets"]);

        var newer = Repo(("tools/Update-GitVersion.ps1", Script("sforge-script: Update-GitVersion 1.3.0", "new body")), targetsCurrent);
        Assert.Equal("newer", States(newer)["Update-GitVersion.ps1"]);

        var modified = Repo(("tools/Update-GitVersion.ps1", Script("sforge-script: Update-GitVersion 1.2.0", "changed body")), targetsCurrent);
        Assert.Equal("modified", States(modified)["Update-GitVersion.ps1"]);

        var crlf = Repo(("tools/Update-GitVersion.ps1", Script("sforge-script: Update-GitVersion 1.2.0", "body").Replace("\n", "\r\n")), targetsCurrent);
        Assert.Equal("current", States(crlf)["Update-GitVersion.ps1"]);
    }

    [Fact]
    [Trait("AC", "version.script-state")]
    public void AMissingCopy_CountsOnlyWhenTheRepositoryUsesTheGenerator()
    {
        var generator = ("tools/Update-GitVersion.ps1", Script("sforge-script: Update-GitVersion 1.2.0", "body"));

        var msbuild = Repo(generator, ("App/App.csproj", "<Project />"));
        var msbuildStates = States(msbuild);
        Assert.Equal("missing", msbuildStates["GitVersion.targets"]);
        Assert.False(msbuildStates.ContainsKey("GitVersion.cmake"));

        var espIdf = Repo(generator, ("CMakeLists.txt", "include($ENV{IDF_PATH}/tools/cmake/project.cmake)\nproject(demo)\n"));
        var espIdfStates = States(espIdf);
        Assert.Equal("missing", espIdfStates["GitVersion.cmake"]);
        Assert.False(espIdfStates.ContainsKey("GitVersion.targets"));

        var firmware = Repo(generator, ("fw.uvprojx", "<Project />"));
        Assert.Equal(["Update-GitVersion.ps1"], States(firmware).Keys);

        var none = Repo(("App/App.csproj", "<Project />"));
        Assert.Empty(VersionCheck.Inspect(none.Root, SforgeConfig.Locate(none.Root), _bundled).Scripts);
    }

    [Fact]
    [Trait("AC", "version.script-state")]
    public void TheCommandLine_ReportsTheStates()
    {
        var repo = Repo(("tools/Update-GitVersion.ps1", Script("ss-workflow-script: Update-GitVersion 1.0.0", "x")),
            ("tools/GitVersion.targets", Script("sforge-script: GitVersion.targets 1.2.0", "targets")));
        var scripts = CheckJson(repo.Root, _bundled)["scripts"]!.AsArray();
        var update = scripts.Single(s => s!["name"]!.GetValue<string>() == "Update-GitVersion.ps1")!;
        Assert.Equal("older", update["state"]!.GetValue<string>());
        Assert.Equal("1.0.0", update["copyVersion"]!.GetValue<string>());
    }
}
