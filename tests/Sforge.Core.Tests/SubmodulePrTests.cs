using System.Diagnostics;
using Sforge.Core.Git;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Tests;

/// <summary>The root PR waits until every changed submodule pointer is on that submodule's target branch.</summary>
public sealed class SubmodulePrTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
    private readonly TempRepo _repo = new();
    private readonly string _worktree;
    private readonly GitRunner _git;
    private readonly string _top;

    public SubmodulePrTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "lib", "Use lib", null, Now));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261215-lib");
        _git = new GitRunner(_worktree);
        _top = Path.GetDirectoryName(_repo.Root)!;
    }

    public void Dispose() => _repo.Dispose();

    private string LibPath => Path.Combine(_worktree, "lib");

    private GitRunner Lib => new(LibPath);

    /// <summary>
    /// Creates a submodule repository with a bare origin whose default branch is <paramref name="defaultBranch"/>
    /// and a develop branch, then adds it to the task worktree as <c>lib</c> and commits the root.
    /// </summary>
    private void AddLib(string defaultBranch = "main", string? sforgeJson = null)
    {
        var source = Path.Combine(_top, "libsrc");
        Directory.CreateDirectory(source);
        var git = new GitRunner(source);
        git.Run("init", "-q", "-b", defaultBranch);
        TempRepo.Configure(git);
        _repo.Commit(git, "lib.txt", "1", "lib 1");
        if (sforgeJson is not null)
        {
            _repo.Commit(git, ".sforge.json", sforgeJson, "chore: set up sforge");
        }

        git.Run("branch", "develop");
        var bare = Path.Combine(_top, "lib.git");
        new GitRunner(_top).Run("clone", "-q", "--bare", source, bare);

        _git.Run("-c", "protocol.file.allow=always", "submodule", "add", "-q", bare, "lib");
        TempRepo.Configure(Lib);
        _git.Run("commit", "-q", "-m", "feat: add lib");
    }

    /// <summary>Commits in lib and points the root at that commit.</summary>
    private string CommitInLibAndPoint(string message)
    {
        _repo.Commit(Lib, "lib.txt", message, message);
        _git.Run("add", "lib");
        _git.Run("commit", "-q", "-m", $"feat: point lib at {message}");
        return Lib.Run("rev-parse", "HEAD").Output;
    }

    /// <summary>
    /// Commits in a second clone of lib's remote, pushes the commit to <paramref name="pushTo"/> when given, and points
    /// the root at it, so lib's checkout in the worktree does not have that commit.
    /// </summary>
    private string CommitElsewhereAndPoint(string? pushTo)
    {
        var other = Path.Combine(_top, "libother");
        new GitRunner(_top).Run("clone", "-q", Path.Combine(_top, "lib.git"), other);
        var git = new GitRunner(other);
        TempRepo.Configure(git);
        _repo.Commit(git, "lib.txt", "elsewhere", "lib elsewhere");
        var commit = git.Run("rev-parse", "HEAD").Output;
        if (pushTo is not null)
        {
            git.Run("push", "-q", "origin", $"HEAD:refs/heads/{pushTo}");
        }

        _git.Run("update-index", "--cacheinfo", $"160000,{commit},lib");
        _git.Run("commit", "-q", "-m", "feat: point lib at a commit made elsewhere");
        return commit;
    }

    private IReadOnlyList<SubmoduleState> Check(string rootPlatform = "none") =>
        Submodules.Changed(_worktree, "develop", rootPlatform, () => null);

    [Fact]
    [Trait("AC", "submodule-pr.none")]
    public void NoSubmodules_NothingIsListedAndThePrIsNotBlocked()
    {
        _repo.Commit(_git, "a.txt", "a", "feat: a");

        Assert.Empty(Check());
        Assert.DoesNotContain(PrCommands.Problems(new Workshop(_worktree)), p => p.Contains("ubmodule", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("AC", "submodule-pr.on-target")]
    public void PointerOnTheTargetBranch_Passes()
    {
        AddLib();

        var lib = Assert.Single(Check());
        Assert.Equal("lib", lib.Path);
        Assert.Equal("main", lib.Target);
        Assert.True(lib.OnTarget);
        Assert.Null(lib.Problem);
        Assert.DoesNotContain(PrCommands.Problems(new Workshop(_worktree)), p => p.Contains("lib", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("AC", "submodule-pr.feature-branch")]
    public void PointerOnAFeatureBranch_BlocksThePrUntilItIsMerged()
    {
        AddLib();
        Lib.Run("checkout", "-q", "-b", "feat/x");
        var commit = CommitInLibAndPoint("lib 2");

        var lib = Assert.Single(Check());
        Assert.False(lib.OnTarget);
        Assert.Equal("main", lib.Target);
        var problem = Assert.Single(PrCommands.Problems(new Workshop(_worktree)), p => p.Contains("lib", StringComparison.Ordinal));
        Assert.Contains(commit[..7], problem);
        Assert.Contains("main", problem);

        // The submodule PR merges on the server; the check sees it after its fetch.
        Lib.Run("push", "-q", "origin", "HEAD:main");
        Lib.Run("update-ref", "refs/remotes/origin/main", "HEAD~1");

        var merged = Assert.Single(Check());
        Assert.True(merged.OnTarget);
        Assert.Null(merged.Problem);
    }

    [Fact]
    [Trait("AC", "submodule-pr.target-from-config")]
    public void TargetBranch_ComesFromTheSubmodulesSforgeJson()
    {
        AddLib(sforgeJson: "{ \"version\": 1, \"baseBranch\": \"develop\" }\n");
        var commit = CommitInLibAndPoint("lib 2");
        Lib.Run("push", "-q", "origin", "HEAD:main");

        var lib = Assert.Single(Check());
        Assert.Equal("develop", lib.Target);
        Assert.Equal(".sforge.json", lib.TargetSource);
        Assert.False(lib.OnTarget);
        Assert.Contains("develop", lib.Problem);

        Lib.Run("push", "-q", "origin", $"{commit}:refs/heads/develop");

        Assert.True(Assert.Single(Check()).OnTarget);
    }

    [Fact]
    [Trait("AC", "submodule-pr.default-fallback")]
    public void WithoutSforgeJson_TheRemoteDefaultBranchIsTheTarget()
    {
        AddLib(defaultBranch: "trunk");

        var lib = Assert.Single(Check());
        Assert.Equal("trunk", lib.Target);
        Assert.Equal("remote default", lib.TargetSource);
        Assert.True(lib.OnTarget);
    }

    [Fact]
    [Trait("AC", "submodule-pr.default-fallback")]
    public void WithoutSforgeJsonAndRemoteHead_MainThenMasterIsTheTarget()
    {
        AddLib(defaultBranch: "master");
        Lib.Run("remote", "set-head", "origin", "--delete");

        var lib = Assert.Single(Check());
        Assert.Equal("master", lib.Target);
        Assert.Equal("fallback", lib.TargetSource);
        Assert.True(lib.OnTarget);
    }

    [Fact]
    [Trait("AC", "submodule-pr.mixed-platform")]
    public void MixedGitHubAndGitLab_IsReportedAsNotSupported()
    {
        AddLib(sforgeJson: "{ \"version\": 1, \"baseBranch\": \"main\", \"platform\": \"github\" }\n");

        var lib = Assert.Single(Check(rootPlatform: "gitlab"));
        Assert.Equal("github", lib.Platform);
        Assert.Contains("not supported", lib.Problem);

        Assert.Null(Assert.Single(Check(rootPlatform: "github")).Problem);
    }

    [Fact]
    [Trait("AC", "submodule-pr.not-checked-out")]
    public void AChangedSubmoduleThatIsNotCheckedOut_NamesTheInitCommand()
    {
        AddLib();
        _git.Run("submodule", "deinit", "-q", "-f", "lib");

        var lib = Assert.Single(Check());
        Assert.False(lib.OnTarget);
        Assert.Contains("git submodule update --init lib", lib.Problem);
    }

    [Fact]
    [Trait("AC", "submodule-pr.missing-commit")]
    public void APointedCommitOnlyOnTheRemote_IsFetchedBeforeItIsJudged()
    {
        AddLib(sforgeJson: "{ \"version\": 1, \"baseBranch\": \"develop\" }\n");
        var commit = CommitElsewhereAndPoint(pushTo: "feat/elsewhere");

        var lib = Assert.Single(Check());
        Assert.Equal("develop", lib.Target);
        Assert.Equal(".sforge.json", lib.TargetSource);
        Assert.False(lib.OnTarget);
        Assert.Contains(commit[..7], lib.Problem);
    }

    [Fact]
    [Trait("AC", "submodule-pr.missing-commit")]
    public void APointedCommitThatNeitherTheCheckoutNorTheRemoteHas_AsksToPushIt()
    {
        AddLib();
        var commit = CommitElsewhereAndPoint(pushTo: null);

        var lib = Assert.Single(Check());
        Assert.False(lib.OnTarget);
        Assert.Contains(commit[..7], lib.Problem);
        Assert.Contains("push", lib.Problem);
        Assert.DoesNotContain("not on its target branch", lib.Problem);
    }

    [Fact]
    [Trait("AC", "submodule-pr.fetch-timeout")]
    public void AFetchThatHangs_GivesUpAndJudgesWhatIsFetched()
    {
        AddLib();
        Lib.Run("remote", "set-url", "origin", "ssh://git.example.invalid/lib.git");
        Lib.Run("config", "core.sshCommand", "sleep 30; true");

        var clock = Stopwatch.StartNew();
        var lib = Assert.Single(Submodules.Changed(_worktree, "develop", "none", () => null, TimeSpan.FromSeconds(2)));
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"The check took {clock.Elapsed}.");
        Assert.True(lib.OnTarget);
    }

    [Fact]
    [Trait("AC", "submodule-pr.fetch-failed")]
    public void AMissingCommitWhoseFetchFails_IsReportedAsAFailedFetch()
    {
        AddLib();
        var commit = CommitElsewhereAndPoint(pushTo: "feat/elsewhere");
        Lib.Run("remote", "set-url", "origin", Path.Combine(_top, "gone.git"));

        var lib = Assert.Single(Check());
        Assert.False(lib.OnTarget);
        Assert.Contains(commit[..7], lib.Problem);
        Assert.Contains("fetch", lib.Problem);
        Assert.DoesNotContain("push", lib.Problem);
        Assert.DoesNotContain("not on its target branch", lib.Problem);
    }
}
