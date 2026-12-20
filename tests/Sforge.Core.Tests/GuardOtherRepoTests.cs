using System.Text.Json.Nodes;
using Sforge.Core.Hooks;

namespace Sforge.Core.Tests;

/// <summary>A push is judged by the repository it acts on, not by the one the session sits in.</summary>
public sealed class GuardOtherRepoTests : IDisposable
{
    private readonly TempRepo _session = new();
    private readonly TempRepo _other = new();

    public void Dispose()
    {
        _session.Dispose();
        _other.Dispose();
    }

    private string Other => _other.Root.Replace('\\', '/');

    private string Session => _session.Root.Replace('\\', '/');

    private static void Checkout(TempRepo repo, string branch)
    {
        if (repo.Git.BranchExists(branch))
        {
            repo.Git.Run("checkout", "-q", branch);
        }
        else
        {
            repo.Git.Run("checkout", "-q", "-b", branch);
        }
    }

    /// <summary>The reason the hook asks with for a command of the session's folder, or null when it lets it run.</summary>
    private string? Ask(string command)
    {
        var input = new JsonObject
        {
            ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = "Bash",
            ["tool_input"] = new JsonObject { ["command"] = command },
            ["cwd"] = _session.Root,
        };
        return ClaudeHooks.PreToolUse(input.ToJsonString()) is { } output
            ? JsonNode.Parse(output)!["hookSpecificOutput"]!["permissionDecisionReason"]!.GetValue<string>()
            : null;
    }

    private string Fill(string command) => command
        .Replace("{B}", Other)
        .Replace("{B-backslash}", _other.Root)
        .Replace("{B-msys}", "/" + char.ToLowerInvariant(Other[0]) + Other[2..])
        .Replace("{B-relative}", Path.GetRelativePath(_session.Root, _other.Root).Replace('\\', '/'))
        .Replace("{A}", Session);

    [Theory]
    [Trait("AC", "guard.other-repo")]
    [InlineData("git -C {B} push")]
    [InlineData("git -C \"{B-backslash}\" push origin")]
    [InlineData("git -C {B} push origin HEAD")]
    [InlineData("git -C {B-msys} push")]
    [InlineData("git -C {B-relative} push")]
    [InlineData("git -c core.pager=cat -C {B} push")]
    [InlineData("cd {B} && git push")]
    [InlineData("cd {B-msys} && git push")]
    [InlineData("cd {B-relative} && git add . && git push")]
    [InlineData("pushd {B}; git push")]
    [InlineData("Set-Location {B}; git push")]
    [InlineData("Set-Location -Path '{B-backslash}'; git push")]
    [InlineData("Push-Location -LiteralPath '{B-backslash}'; git push")]
    public void APushInAnotherRepository_IsJudgedByItsBranch(string command)
    {
        Checkout(_session, "feat/a");
        Checkout(_other, "develop");
        Assert.Contains("git-push-protected", Ask(Fill(command)));

        Checkout(_other, "feat/b");
        Assert.Null(Ask(Fill(command)));
    }

    [Fact]
    [Trait("AC", "guard.other-repo-rules")]
    public void APushInAnotherRepository_IsJudgedByItsProtectedBranches()
    {
        Checkout(_session, "feat/a");
        Checkout(_other, "feat/b");
        File.WriteAllText(Path.Combine(_other.Root, ".sforge.json"), """{ "version": 1, "baseBranch": "dev", "mainBranch": "master" }""");

        Assert.Contains("git-push-protected", Ask($"git -C {Other} push origin dev"));
        Assert.Contains("git-push-protected", Ask($"cd {Other} && git push origin HEAD:master"));
        Assert.Null(Ask($"git -C {Other} push origin develop"));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cd {B} && git push", false)]
    [InlineData("git -C {B} push", false)]
    [InlineData("cd {B} && git status; cd {A} && git push", true)]
    [InlineData("pushd {B}; git status; popd; git push", true)]
    [InlineData("(cd {B} && git status); git push", true)]
    [InlineData("git -C {B} status; git push", true)]
    [InlineData("cd {B}/no-such-folder; git push", true)]
    public void TheSessionRepository_CountsOnlyWhereTheCommandActsOnIt(string command, bool asks)
    {
        Checkout(_session, "develop");
        Checkout(_other, "feat/b");

        Assert.Equal(asks, Ask(Fill(command)) is not null);
    }

    [Theory]
    [Trait("AC", "guard.unknown-folder")]
    [InlineData("cd \"$DIR\" && git push")]
    [InlineData("git -C \"$DIR\" push")]
    [InlineData("git -C \"$(dirname x)\" push origin HEAD")]
    [InlineData("Set-Location $dir; git push")]
    [InlineData("git --git-dir={B}/.git push")]
    [InlineData("git --git-dir {B}/.git --work-tree {B} push")]
    public void APushInAFolderTheGuardCannotTell_Asks(string command)
    {
        Checkout(_session, "feat/a");

        var reason = Ask(Fill(command));

        Assert.Contains("git-push-protected", reason);
        Assert.Contains("cannot tell", reason);
    }

    [Fact]
    [Trait("AC", "guard.unknown-folder")]
    public void ANamedBranchInAFolderTheGuardCannotTell_IsJudgedByItsName()
    {
        Checkout(_session, "feat/a");

        Assert.Null(Ask("git -C \"$DIR\" push origin feat/a"));
        Assert.Contains("git-push-protected", Ask("git -C \"$DIR\" push origin develop"));
    }
}
