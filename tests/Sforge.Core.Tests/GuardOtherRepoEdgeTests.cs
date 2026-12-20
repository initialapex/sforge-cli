using System.Text.Json.Nodes;
using Sforge.Core.Config;
using Sforge.Core.Guard;
using Sforge.Core.Hooks;

namespace Sforge.Core.Tests;

/// <summary>
/// How the guard follows a line to the folder of a push where the text of a <c>cd</c> is not the whole story: it may
/// not run, it may not last, or it is not a command at all. A is the session's folder, B another one.
/// </summary>
public sealed class GuardOtherRepoEdgeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sforge-guard-");

    public GuardOtherRepoEdgeTests()
    {
        _root.CreateSubdirectory("A");
        _root.CreateSubdirectory("B");
        _root.CreateSubdirectory("C");
    }

    public void Dispose() => _root.Delete(recursive: true);

    private string Folder(string name) => Path.Combine(_root.FullName, name);

    private string Fill(string command) => command
        .Replace("{Bw}", Folder("B"))
        .Replace("{A}", Folder("A").Replace('\\', '/'))
        .Replace("{B}", Folder("B").Replace('\\', '/'))
        .Replace("{C}", Folder("C").Replace('\\', '/'));

    /// <summary>The rules that ask when only the repository in <paramref name="onDevelop"/> sits on develop.</summary>
    private string[] Rules(string command, string onDevelop) =>
        GuardRules.Classify(Fill(command), Folder("A"), folder =>
                new GuardContext(["develop", "main"], folder == Folder(onDevelop) ? "develop" : "feat/x"))
            .Select(f => f.Rule).ToArray();

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cat > s.sh <<EOF\ncd {B}\nEOF\ngit push")]
    [InlineData("cat > s.sh <<'EOF'\ncd {B}\nEOF\ngit push")]
    [InlineData("cat > s.sh <<\"EOF\"\r\ncd {B}\r\nEOF\r\ngit push")]
    [InlineData("cat > s.sh <<-EOF\n\tcd {B}\n\tEOF\ngit push")]
    [InlineData("cat <<EOF > s.sh && git push\ncd {B}\nEOF")]
    [InlineData("cat <<A <<'B' # two\ncd {B}\nA\ncd {B}\nB\ngit push")]
    [InlineData("git commit -m \"$(cat <<'EOF'\nuse \"x\ncd {B}\ny\" here\nEOF\n)\" && git push")]
    [InlineData("git commit -m \"$(cat <<'EOF'\na 5\" screen\nEOF\n)\" && git push")]
    [InlineData("git commit -m $(cat <<EOF\ncd {B}\nEOF\n); (cd {B}; ls ); git push")]
    [InlineData("@'\nit's\ncd {B}\n'@ | Set-Content s.sh; git push")]
    [InlineData("$text = @\"\nsay \"x\ncd {B}\n\"@\ngit push")]
    [InlineData("# see notes; cd {B}\ngit push")]
    [InlineData("ls # don't; cd {B}\ngit push")]
    [InlineData("<#\ncd {B}\n#>\ngit push")]
    [InlineData("x=$(git fetch; cd {B}; pwd); git push")]
    [InlineData("bash <<EOF\ncd {B}\nEOF\ngit push")]
    public void ACdThatTheShellDoesNotRun_DoesNotMoveTheGuard(string command)
    {
        Assert.Contains("git-push-protected", Rules(command, onDevelop: "A"));
        Assert.Empty(Rules(command, onDevelop: "B"));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cd {B} | cat; git push")]
    [InlineData("pushd {B} | cat; git push")]
    [InlineData("test -d x && cd {B}; git push")]
    [InlineData("test -d x || cd {B}; git push")]
    [InlineData("test -d x && pushd {B}; git push")]
    [InlineData("test -d x && cd {B} && ls; git push")]
    [InlineData("test -d x && { cd {B}; ls; }; git push")]
    [InlineData("root=$(git rev-parse x) && cd {B}; git push")]
    [InlineData("if test -d x; then cd {B}; fi; git push")]
    [InlineData("if test -d x; then ls; else cd {B}; fi\ngit push")]
    [InlineData("if a; then ls; elif b; then cd {B}; fi && git push")]
    [InlineData("if a; then if b; then cd {B}; fi; fi; git push")]
    [InlineData("for d in x; do cd {B}; done; git push")]
    [InlineData("case $x in\na)\ncd {B}\n;;\nesac\ngit push")]
    [InlineData("if (Test-Path x) { Set-Location {Bw} }; git push")]
    [InlineData("if (Test-Path x) { ls } else { Set-Location {Bw} }\ngit push")]
    public void ACdThatMayNotRun_LeavesBothFolders(string command)
    {
        Assert.Contains("git-push-protected", Rules(command, onDevelop: "A"));
        Assert.Contains("git-push-protected", Rules(command, onDevelop: "B"));
        Assert.Empty(Rules(command, onDevelop: "C"));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cd {B} && git push")]
    [InlineData("cd {B}; git push")]
    [InlineData("cd {B} || exit 1; git push")]
    [InlineData("cd {B} || { echo no; exit 1; }; git push")]
    [InlineData("git fetch && cd {B} && git push")]
    [InlineData("git fetch && cd {B} && git add . && git push 2>&1 | tail -3")]
    [InlineData("test -d x && cd {C}; cd {B}; git push")]
    [InlineData("if cd {B}; then git push; fi")]
    [InlineData("if test -d x; then cd {B}; git push; fi")]
    [InlineData("if (Test-Path x) { Set-Location {Bw}; git push }")]
    [InlineData("Set-Location {Bw} | Out-Null; git push")]
    [InlineData("cat <<EOF\nx\nEOF\ncd {B}; git push")]
    [InlineData("cat <<< EOF\ncd {B}; git push\nEOF")]
    [InlineData("echo $((1<<4))\ncd {B}; git push")]
    public void ACdThatRuns_MovesTheGuard(string command)
    {
        Assert.Empty(Rules(command, onDevelop: "A"));
        Assert.Contains("git-push-protected", Rules(command, onDevelop: "B"));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("pushd {C}; test -d x && pushd {B}; popd; git push")]
    [InlineData("cd {B} || git push")]
    [InlineData("cd \"$DIR\" || git push")]
    public void APushThatRunsWhereTheLineCameFrom_IsJudgedThere(string command) =>
        Assert.Contains("git-push-protected", Rules(command, onDevelop: "A"));

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("bash <<EOF\ngit push origin develop\nEOF")]
    [InlineData("cat <<'EOF' | ssh host bash\ngit push origin develop\nEOF")]
    [InlineData("cat <<EOF\ngit push origin develop")]
    [InlineData("git push origin \\#x develop")]
    public void ACommandThatAShellStillReads_IsJudged(string command) =>
        Assert.Contains("git-push-protected", Rules(command, onDevelop: "C"));

    [Fact]
    [Trait("AC", "guard.leaves-session-repo")]
    public void AFindingOfBothFolders_IsNamedOnce() =>
        Assert.Equal(["git-push-force"], Rules("test -d x && cd {B}; git push --force origin feat/x", onDevelop: "C"));

    [Theory]
    [Trait("AC", "guard.other-repo")]
    [InlineData("git -C {B} push origin 2>&1")]
    [InlineData("git -C {B} push origin > log.txt")]
    [InlineData("git -C {B} push origin >>log.txt 2>> err.txt < /dev/null")]
    [InlineData("git -C {B} push origin &> log.txt")]
    [InlineData("git -C {B} push origin *>$null")]
    [InlineData("cd {B} && git push origin 2>&1 | tail -3")]
    [InlineData("cd {B} > /dev/null && git push")]
    [InlineData("cd {B} >/dev/null 2>&1; git push")]
    [InlineData("pushd {B}>/dev/null; git push")]
    [InlineData("Set-Location {Bw} 2>$null; git push")]
    [InlineData("Set-Location {Bw} -ErrorAction Stop; git push")]
    [InlineData("Push-Location -StackName s -Path {Bw} -ea Stop; git push")]
    [InlineData("cd {B} # go there\ngit push")]
    [InlineData("cd \"{Bw}\\\"; git push")]
    public void RedirectsOptionsAndComments_AreNotPartOfThePushOrItsFolder(string command)
    {
        Assert.Contains("git-push-protected", Rules(command, onDevelop: "B"));
        Assert.Empty(Rules(command, onDevelop: "A"));
    }

    [Theory]
    [Trait("AC", "guard.other-repo")]
    [InlineData("git push origin 2>&1", true)]
    [InlineData("cd \"{Bw}\\\"; git push origin develop", true)]
    [InlineData("cd \"{Bw}\\\" && git push origin develop", true)]
    [InlineData("git commit -m \"a \\\"b\\\" ; git push origin develop\"", false)]
    [InlineData("git commit -m \"a > b\" && git push origin feat/x", false)]
    public void TheSessionRepository_IsReadTheSameWay(string command, bool asks) =>
        Assert.Equal(asks, Rules(command, onDevelop: "A").Contains("git-push-protected"));

    /// <summary>The reason the hook asks with for a command of <paramref name="cwd"/>, or null when it lets it run.</summary>
    private static string? Ask(string command, string cwd)
    {
        var input = new JsonObject
        {
            ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = "Bash",
            ["tool_input"] = new JsonObject { ["command"] = command },
            ["cwd"] = cwd,
        };
        return ClaudeHooks.PreToolUse(input.ToJsonString()) is { } output
            ? JsonNode.Parse(output)!["hookSpecificOutput"]!["permissionDecisionReason"]!.GetValue<string>()
            : null;
    }

    [Theory]
    [Trait("AC", "guard.other-repo-rules")]
    [InlineData("""{ "version": 2 }""")]
    [InlineData("""{ "version": 1, "baseBranch": "dev", "baseBranch": "dev" }""")]
    [InlineData("<<<<<<< HEAD")]
    public void SettingsThatCannotBeRead_AskAndLoseNoFinding(string settings)
    {
        using var session = new TempRepo();
        using var other = new TempRepo();
        session.Git.Run("checkout", "-q", "-b", "feat/a");
        other.Git.Run("checkout", "-q", "-b", "feat/b");
        File.WriteAllText(SforgeConfig.PathFor(other.Root), settings);
        var b = other.Root.Replace('\\', '/');

        foreach (var push in new[] { $"git -C {b} push", $"cd {b} && git push origin HEAD", $"git -C {b} push origin dev" })
        {
            var reason = Ask(push, session.Root);
            Assert.Contains("git-push-protected", reason);
            Assert.Contains("cannot be read", reason);
            Assert.Contains(SforgeConfig.FileName, reason);
        }

        Assert.Contains("'develop'", Ask($"git -C {b} push origin develop", session.Root));
        Assert.Contains("git-push-force", Ask($"git -C {b} push --force origin feat/b", session.Root));
        Assert.Contains("gh-pr-merge", Ask($"cd {b} && git push && gh pr merge 3 --merge", session.Root));

        // The broken file is the session's own here.
        Assert.Contains("cannot be read", Ask("git push", other.Root));
        Assert.Contains("gh-pr-merge", Ask("gh pr merge 3; git push", other.Root));
        Assert.Null(Ask("git status", other.Root));
        Assert.Null(Ask("git stash push", other.Root));
    }
}