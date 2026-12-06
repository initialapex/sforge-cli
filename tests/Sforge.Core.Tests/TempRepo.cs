using Sforge.Core.Git;

namespace Sforge.Core.Tests;

/// <summary>A throwaway git repository with main and develop branches, deleted on dispose.</summary>
public sealed class TempRepo : IDisposable
{
    public string Root { get; }

    public GitRunner Git { get; }

    private readonly List<string> _extraFolders = [];

    public TempRepo(bool withDevelop = true)
    {
        Root = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "repo");
        Directory.CreateDirectory(Root);
        Git = new GitRunner(Root);
        Git.Run("init", "-q", "-b", "main");
        Configure(Git);
        File.WriteAllText(Path.Combine(Root, "README.md"), "# test\n");
        Git.Run("add", ".");
        Git.Run("commit", "-q", "-m", "initial");
        if (withDevelop)
        {
            Git.Run("branch", "develop");
        }
    }

    /// <summary>
    /// Sets up sforge as a finished setup looks: the setup workshop's commit is merged into develop
    /// and the workshop is closed.
    /// </summary>
    public void SetUpSforge(string? executable = null)
    {
        Setup.SetupService.Run(new Setup.SetupOptions(Root, executable, false, () => null,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero)));
        var worktree = Config.SforgeConfig.SetupWorkshop(Root);
        if (worktree is null)
        {
            return;
        }

        Git.Run("update-ref", "refs/heads/develop", Setup.SetupService.SetupBranch);
        Git.Run("worktree", "remove", "--force", worktree);
        Git.Run("branch", "-D", Setup.SetupService.SetupBranch);
    }

    public static void Configure(GitRunner git)
    {
        git.Run("config", "user.name", "Test");
        git.Run("config", "user.email", "test@example.invalid");
        git.Run("config", "commit.gpgsign", "false");
        git.Run("config", "core.autocrlf", "false");
    }

    /// <summary>Adds a bare repository as origin and pushes main and develop to it.</summary>
    public string AddOrigin()
    {
        var bare = Path.Combine(Path.GetDirectoryName(Root)!, "origin.git");
        _extraFolders.Add(bare);
        new GitRunner(Path.GetDirectoryName(Root)!).Run("init", "-q", "--bare", "-b", "main", bare);
        Git.Run("remote", "add", "origin", bare);
        Git.Run("push", "-q", "origin", "main", "develop");
        Git.Run("fetch", "-q", "origin");
        return bare;
    }

    /// <summary>Clones origin into a second checkout, to make commits that only the remote has.</summary>
    public GitRunner CloneOrigin(string bare)
    {
        var clone = Path.Combine(Path.GetDirectoryName(Root)!, "clone");
        _extraFolders.Add(clone);
        new GitRunner(Path.GetDirectoryName(Root)!).Run("clone", "-q", bare, clone);
        var git = new GitRunner(clone);
        Configure(git);
        return git;
    }

    public void Commit(GitRunner git, string file, string content, string message)
    {
        File.WriteAllText(Path.Combine(git.WorkingDirectory, file), content);
        git.Run("add", file);
        git.Run("commit", "-q", "-m", message);
    }

    public void Dispose()
    {
        var top = Path.GetDirectoryName(Root)!;
        try
        {
            foreach (var file in Directory.EnumerateFiles(top, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(top, recursive: true);
        }
        catch (IOException)
        {
            // A temp folder left behind does no harm.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
