using System.Text.Json.Nodes;
using Sforge.Core.Doctor;

namespace Sforge.Core.Tests;

/// <summary>
/// <c>sforge doctor</c> when the marketplace is a folder on this machine: Claude Code runs the plugin from that folder,
/// while <c>installPath</c> names the copy in its cache.
/// </summary>
public sealed class DoctorOfflineTests : IDisposable
{
    private const string PinnedVersion = "0.3.0";
    private readonly TempRepo _repo = new();
    private readonly FakeTools _tools = new();
    private readonly string _cache;
    private readonly string _marketplace;

    public DoctorOfflineTests()
    {
        var parent = Path.GetDirectoryName(_repo.Root)!;
        _cache = CreatePlugin(Path.Combine(parent, "cache"));
        _marketplace = CreatePlugin(Path.Combine(parent, "marketplace"));

        // What session-start records in an offline install: the executable of the folder the hooks run from.
        _repo.SetUpSforge(Exe(_marketplace));

        _tools.Answer("claude --version", 0, "2.1.358 (Claude Code)");
        _tools.Answer("git --version", 0, "git version 2.56.0.windows.2");
    }

    public void Dispose() => _repo.Dispose();

    private static string Exe(string plugin) => Path.Combine(plugin, "tools", "sforge.exe");

    private string CreatePlugin(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, "tools"));
        File.WriteAllText(Path.Combine(folder, "tools", "sforge-cli.json"),
            $$"""{ "version": "{{PinnedVersion}}", "url": "https://example.invalid/v{version}/sforge.exe", "sha256": "" }""");
        File.WriteAllText(Exe(folder), "#!/bin/sh\nexit 0\n");
        _tools.Answer($"{Exe(folder)} --version", 0, PinnedVersion);
        return folder;
    }

    private void ListPlugin(string? readFromFolder)
    {
        var entry = new JsonObject
        {
            ["id"] = "sforge@sforge",
            ["version"] = PinnedVersion,
            ["scope"] = "user",
            ["enabled"] = true,
            ["installPath"] = _cache,
        };
        if (readFromFolder is not null)
        {
            entry["readFromFolder"] = readFromFolder;
        }

        _tools.Answer("claude plugin list --json", 0, new JsonArray(entry).ToJsonString());
    }

    private void ListMarketplaces(params JsonObject[] marketplaces) =>
        _tools.Answer("claude plugin marketplace list --json", 0, new JsonArray([.. marketplaces]).ToJsonString());

    private static JsonObject FolderMarketplace(string name, string path) =>
        new() { ["name"] = name, ["source"] = "directory", ["path"] = path, ["installLocation"] = path };

    private DoctorItem Item(string id) =>
        DoctorService.Check(new DoctorOptions(_repo.Root, null, _tools)).Items.Single(i => i.Id == id);

    private void AssertRunsFrom(string plugin)
    {
        var cli = Item("cli");
        Assert.True(cli.Status == DoctorService.Ok, cli.Detail);
        Assert.Equal(Exe(plugin), cli.Facts["path"]);
        var repoCli = Item("repo-cli");
        Assert.True(repoCli.Status == DoctorService.Ok, repoCli.Detail);
        Assert.Equal(Exe(plugin), repoCli.Facts["expected"]);
    }

    [Fact]
    [Trait("AC", "doctor.offline-folder")]
    public void TheFolderClaudeCodeReadsFrom_IsThePlugin()
    {
        ListPlugin(readFromFolder: _marketplace);

        AssertRunsFrom(_marketplace);
    }

    [Fact]
    [Trait("AC", "doctor.offline-folder")]
    public void ACliOfAnotherVersionInThatFolder_IsInstalledThere()
    {
        ListPlugin(readFromFolder: _marketplace);
        _tools.Answer($"{Exe(_marketplace)} --version", 0, "0.2.0");

        var cli = Item("cli");

        Assert.Equal(DoctorService.Block, cli.Status);
        Assert.Equal("0.2.0", cli.Facts["version"]);
        Assert.Contains(Path.Combine(_marketplace, "tools", "Install-SforgeCli.ps1"), cli.Fix!.Commands.Single());
    }

    [Fact]
    [Trait("AC", "doctor.offline-older-claude")]
    public void AnOlderClaudeCode_TakesTheFolderOfTheMarketplace()
    {
        _tools.Answer("claude --version", 0, "2.1.280 (Claude Code)");
        ListPlugin(readFromFolder: null);
        ListMarketplaces(FolderMarketplace("other", @"C:\other"), FolderMarketplace("sforge", _marketplace));

        AssertRunsFrom(_marketplace);
    }

    [Theory]
    [Trait("AC", "doctor.offline-stale")]
    [InlineData(true)]
    [InlineData(false)]
    public void AnotherRecordedPath_IsNeededWithTheFolderInItsFix(bool recordTheCache)
    {
        ListPlugin(readFromFolder: _marketplace);
        var recorded = recordTheCache ? Exe(_cache).Replace('\\', '/') : "C:/gone/tools/sforge.exe";
        _repo.Git.Run("config", "--local", "sforge.exe", recorded);

        var repoCli = Item("repo-cli");

        Assert.Equal(DoctorService.Need, repoCli.Status);
        Assert.Equal(recorded, repoCli.Facts["recorded"]);
        Assert.StartsWith($"& \"{Exe(_marketplace)}\" setup --repo", repoCli.Fix!.Commands.Single());
    }

    // The online install keeps installPath: these pass before and after the fix.
    [Fact]
    public void AGitMarketplace_KeepsTheInstallPath()
    {
        _repo.Git.Run("config", "--local", "sforge.exe", Exe(_cache).Replace('\\', '/'));
        ListPlugin(readFromFolder: null);
        ListMarketplaces(
            FolderMarketplace("other", _marketplace),
            new JsonObject { ["name"] = "sforge", ["source"] = "git", ["url"] = "https://example.invalid/sforge.git", ["installLocation"] = _marketplace });

        AssertRunsFrom(_cache);
    }

    [Theory]
    [InlineData(1, "error: unknown command")]
    [InlineData(0, "not json")]
    [InlineData(0, """[{ "name": "sforge", "source": { "source": "directory" }, "path": 3 }, null, 4]""")]
    public void AnUnreadableMarketplaceList_KeepsTheInstallPath(int exitCode, string output)
    {
        _repo.Git.Run("config", "--local", "sforge.exe", Exe(_cache).Replace('\\', '/'));
        ListPlugin(readFromFolder: null);
        _tools.Answer("claude plugin marketplace list --json", exitCode, output);

        AssertRunsFrom(_cache);
    }
}
