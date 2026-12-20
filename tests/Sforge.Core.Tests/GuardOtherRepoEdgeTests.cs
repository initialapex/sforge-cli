using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sforge.Cli;
using Sforge.Core.Config;
using Sforge.Core.Guard;
using Sforge.Core.Hooks;

namespace Sforge.Core.Tests;

/// <summary>
/// How the guard judges a push where the text of a <c>cd</c> is not the whole story. A plain line is followed from folder
/// to folder; in any other line a push counts in the session's folder and in every folder that the line names. A is the
/// session's folder, B and C are others, and D does not exist.
/// </summary>
public sealed class GuardOtherRepoEdgeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sforge guard-");

    public GuardOtherRepoEdgeTests()
    {
        _root.CreateSubdirectory("A");
        _root.CreateSubdirectory("B");
        _root.CreateSubdirectory("C");
    }

    public void Dispose() => _root.Delete(recursive: true);

    private string Folder(string name) => Path.Combine(_root.FullName, name);

    /// <summary>The folders are written relative to A, because their full path holds a blank; {Bq} is that path.</summary>
    private string Fill(string command) => command
        .Replace("{Bq}", Folder("B").Replace('\\', '/'))
        .Replace("{Bw}", Folder("B"))
        .Replace("{A}", "../A")
        .Replace("{B}", "../B")
        .Replace("{C}", "../C")
        .Replace("{D}", "../D");

    private IReadOnlyList<GuardFinding> Findings(string command, string onDevelop, ShellKind shell, List<string?>? read = null) =>
        GuardRules.Classify(Fill(command), Folder("A"), folder =>
        {
            read?.Add(folder);
            return ContextOf(folder, onDevelop);
        }, shell);

    private GuardContext ContextOf(string? folder, string onDevelop) =>
        new(["develop", "main"], folder == Folder(onDevelop) ? "develop" : "feat/x");

    /// <summary>True when the guard asks while only the repository in <paramref name="onDevelop"/> sits on develop.</summary>
    private bool Asks(string command, string onDevelop, ShellKind shell = ShellKind.Bash) =>
        Findings(command, onDevelop, shell).Count > 0;

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cd {B} && git push")]
    [InlineData("cd {B}; git push")]
    [InlineData("cd {B}\n\ngit push")]
    [InlineData("cd \"{Bq}\"; git push")]
    [InlineData("cd {B} &&\n  git push")]
    [InlineData("cd {B} || exit 1; git push")]
    [InlineData("git fetch && cd {B} && git push")]
    [InlineData("git fetch; cd {B}; git push")]
    [InlineData("test -d x && cd {C}; cd {B}; git push")]
    [InlineData("git fetch && cd {B} && git add . && git push 2>&1 | tail -3")]
    [InlineData("cd {B} && dotnet test && git push")]
    [InlineData("cd {B} && git add -A && git commit -m 'fix: \"x\" (y) $z' && git push && gh pr create --title 'a' --base develop")]
    [InlineData("cd {B} && git add . && git commit -m \"$(cat <<'EOF'\nfix: it's \"x\n\ncd {A}\ngit push origin main\nEOF\n)\" && git push")]
    [InlineData("git -C {B} push -u origin 2>&1 | tail -3")]
    [InlineData("git -C {B} push > log.txt 2>&1")]
    [InlineData("cd {B} > /dev/null && git push")]
    [InlineData("cd {B} >/dev/null 2>&1; git push")]
    [InlineData("cd {B} &>/dev/null; git push")]
    [InlineData("pushd {B} >/dev/null; git push; popd")]
    public void APlainLine_IsFollowedToTheFolderOfThePush(string command)
    {
        Assert.False(Asks(command, onDevelop: "A"));
        Assert.True(Asks(command, onDevelop: "B"));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("Set-Location \"{Bw}\"; git push")]
    [InlineData("Set-Location -LiteralPath '{Bw}'; git push")]
    [InlineData("Set-Location ..\\B; git push 2>&1 | Select-Object -Last 3")]
    [InlineData("Set-Location {B} 2>$null; git push")]
    [InlineData("sl {B}; git push")]
    [InlineData("cd \"{Bw}\\\"; git push")]
    [InlineData("git -C \"{Bw}\" push")]
    public void APlainLineOfPowerShell_IsFollowedToTheFolderOfThePush(string command)
    {
        Assert.False(Asks(command, onDevelop: "A", ShellKind.PowerShell));
        Assert.True(Asks(command, onDevelop: "B", ShellKind.PowerShell));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cd {B} | cat; git push")]
    [InlineData("git status | cd {B} && git push")]
    [InlineData("test -d x && cd {B}; git push")]
    [InlineData("test -d x &&\ncd {B}\ngit push")]
    [InlineData("test -d x || cd {B}; git push")]
    [InlineData("test -d x && cd {B} && ls; git push")]
    [InlineData("true || cd {B} && git push")]
    [InlineData("cd {B} > no-such/log; git push")]
    [InlineData("cd {B} 2>$null; git push")]
    [InlineData("cd -P {B}; git push")]
    [InlineData("npm run clean; cd {B}; git push")]
    [InlineData("rm -rf {B}; cd {B}; git push")]
    [InlineData("cd {B}; eval 'cd {A}'; git push")]
    [InlineData("cd {B} && git switch develop && git push")]
    [InlineData("Set-Location {B}; git push")]
    [InlineData("CD {B}; git push")]
    [InlineData("cd {B}\r\ngit push")]
    [InlineData("echo a > x\\\ncd {B}\ngit push")]
    [InlineData("if cd {B}; then git push; fi")]
    [InlineData("(cd {B} && git push)")]
    [InlineData("out=$(cd {B} && git push 2>&1); echo $out")]
    [InlineData("X=1 && cd {B} && git push")]
    [InlineData("cd {B} # go there\ngit push")]
    [InlineData("git -C {B} push origin *>$null")]
    [InlineData("cat > s.sh <<EOF\ncd {B}\nEOF\ngit push")]
    public void AFolderThatIsNotCertain_CountsTogetherWithTheSessions(string command)
    {
        Assert.True(Asks(command, onDevelop: "A"));
        Assert.True(Asks(command, onDevelop: "B"));
        Assert.False(Asks(command, onDevelop: "C"));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("Set-Location /c/x; git push")]
    [InlineData("cd {B} > /dev/null; git push")]
    [InlineData("if ($false) { $h = @{ a = 1 }; Set-Location {B} }; git push")]
    [InlineData("git commit -m \"it \u201d; cd {B}; echo \u201c\"; git push")]
    public void AFormThatPowerShellReadsInItsOwnWay_CountsTheSessionsFolder(string command) =>
        Assert.True(Asks(command, onDevelop: "A", ShellKind.PowerShell));

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cd {B} || git push")]
    [InlineData("cd \"$DIR\" || git push")]
    [InlineData("pushd {B}; popd; git push")]
    [InlineData("root=$( cd {B} && pwd ); git push")]
    [InlineData("x=`git fetch; cd {B}; pwd`; git push")]
    [InlineData("[ -d nope ] && \\\n cd {B}\ngit push")]
    [InlineData("popd && cd {B}; git push")]
    [InlineData("if false; then echo }; cd {B}; fi; git push")]
    [InlineData("git -C={B} push")]
    public void APushThatMayRunInTheSessionsFolder_IsJudgedThere(string command) =>
        Assert.True(Asks(command, onDevelop: "A"));

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("cat > s.sh <<'EOF'\ngit push origin main\nEOF\nbash s.sh")]
    [InlineData("{ cat <<'EOF'\ngit push origin main\nEOF\n} | bash")]
    [InlineData("$SHELL <<EOF\ngit push origin main\nEOF")]
    [InlineData("source /dev/stdin <<EOF\ngit push origin main\nEOF")]
    [InlineData("bash <<EOF\ngit push origin develop\nEOF")]
    [InlineData("git commit -m Fix\\ #12 && git push origin main")]
    [InlineData("echo $((1<<2))\ngit push origin main\n2")]
    [InlineData("cd {B} && git push origin main")]
    [InlineData("git commit -m \"$(cat <<'EOF'\na \"b\nEOF\n)\" && git push origin main")]
    public void ANamedProtectedBranch_IsSeen(string command) => Assert.True(Asks(command, onDevelop: "C"));

    [Theory]
    [Trait("AC", "guard.other-repo-rules")]
    [InlineData("git worktree add {D} main && git -C {D} push")]
    [InlineData("git clone u {D} && git -C {D} push origin master")]
    [InlineData("git clone u {D} && cd {D} && git push origin master")]
    [InlineData("git -C {D} push origin master")]
    public void ARepositoryThatIsNotOnDiskYet_IsJudgedByTheSessions(string command) =>
        Assert.NotEmpty(GuardRules.Classify(Fill(command), Folder("A"), _ => new GuardContext(["master"], "master"), ShellKind.Bash));

    [Theory]
    [Trait("AC", "guard.unknown-folder")]
    [InlineData(@"cd '\\192.0.2.1\x'; git push")]
    [InlineData("cd //192.0.2.1/x && git push")]
    [InlineData(@"git -C '\\192.0.2.1\x' push")]
    [InlineData(@"git -C '\\.\pipe\x' push")]
    [InlineData("if true; then cd //192.0.2.1/x; fi; git push")]
    public void AFolderOnAnotherMachine_IsNotKnownAndNotLookedAt(string command)
    {
        // 192.0.2.1 never answers: one look at it takes 20 s.
        var clock = Stopwatch.StartNew();
        Assert.Contains(Findings(command, onDevelop: "C", ShellKind.Bash), f => f.Reason.Contains("cannot tell"));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    [Theory]
    [Trait("AC", "guard.other-repo")]
    [InlineData("git push origin 2>&1", true)]
    [InlineData("git push origin > log.txt", true)]
    [InlineData("if true; then git push origin >>log.txt 2>> err.txt < /dev/null; fi", true)]
    [InlineData("(git push origin)", true)]
    [InlineData("git push origin main>log.txt", true)]
    [InlineData("git commit -m \"a > b\" && git push origin feat/x", false)]
    [InlineData("git push origin feat/x 2>&1", false)]
    public void ARedirect_IsNotPartOfThePush(string command, bool asks) => Assert.Equal(asks, Asks(command, onDevelop: "A"));

    [Fact]
    [Trait("AC", "guard.leaves-session-repo")]
    public void AFindingOfBothFolders_IsNamedOnce() =>
        Assert.Equal(["git-push-force"],
            Findings("test -d x && cd {B}; git push --force origin feat/x", onDevelop: "C", ShellKind.Bash).Select(f => f.Rule));

    /// <summary>
    /// The lines that broke two earlier designs, each of which read more of the shell than this one. The old rules judge
    /// every push in the session's folder; a finding of theirs may go only when the guard followed the line elsewhere,
    /// and then it has not read the session's folder at all.
    /// </summary>
    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("A", ShellKind.Bash)]
    [InlineData("A", ShellKind.PowerShell)]
    [InlineData("A", ShellKind.Unknown)]
    [InlineData("B", ShellKind.Bash)]
    [InlineData("B", ShellKind.PowerShell)]
    public void AnOddLine_KeepsEveryFindingOfTheSessionsRules(string onDevelop, ShellKind shell)
    {
        using var stream = typeof(GuardOtherRepoEdgeTests).Assembly.GetManifestResourceStream("GuardOddLines.json")!;
        var lines = JsonSerializer.Deserialize<string[]>(stream)!;
        Assert.True(lines.Length > 500);

        var lost = new List<string>();
        foreach (var line in lines)
        {
            var read = new List<string?>();
            var now = Findings(line, onDevelop, shell, read);
            var old = GuardRules.ClassifyInSession(Fill(line), ContextOf(Folder("A"), onDevelop));
            if (old.Select(f => f.Rule).Except(now.Select(f => f.Rule)).Any() && (read.Count == 0 || read.Contains(Folder("A"))))
            {
                lost.Add(line);
            }
        }

        Assert.Empty(lost);
    }

    public static TheoryData<string, string> LongLines => new()
    {
        { "60 pushes", Repeat("git push origin feat/x\n", 60) },
        { "60 pushes, not plain", "x=1\n" + Repeat("git push origin feat/x\n", 60) },
        { "20000 pushd", Repeat("pushd .;", 20000) + "git push" },
        { "20000 pushd, not plain", "x=1;" + Repeat("pushd .;", 20000) + "git push" },
        { "pushd to and fro", Repeat("a && pushd ../B; a && pushd ../A; ", 5000) + "git push" },
        { "folders that do not exist", "x=1;" + string.Concat(Enumerable.Range(0, 16000).Select(i => $"cd n{i};")) + "git push" },
        { "one command of cd", "echo $x " + Repeat("cd ", 66000) + "\ngit push" },
        { "one word", "echo " + new string('a', 200000) + "\ngit push" },
        { "one word, not plain", "echo " + new string('a', 200000) + "$\ngit push" },
        { "nested here-documents", string.Concat(Enumerable.Range(0, 14000).Select(i => $"bash <<E{i}\n")) + "git push" },
        { "here-strings", Repeat("@'\n", 66000) + "git push" },
        { "signs in quotes", "echo \"$(" + new string('<', 200000) + "\"\ngit push" },
        { "a long message", "git commit -m \"$(cat <<'EOF'\n" + Repeat("it's \"x\" $(y) `z`\n", 10000) + "EOF\n)\" && git push" },
        { "a message without an end", Repeat("git commit -m \"$(cat <<'EOF'\n", 6000) + "\ngit push" },
        { "groups", new string('(', 100000) + "git push" + new string(')', 100000) },
        { "blocks", Repeat("if a; then ", 18000) + "git push" },
        { "substitutions", "echo " + Repeat("$(", 100000) + "\ngit push" },
    };

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    /// <summary>
    /// A hook that overflows the stack or runs into its time limit lets the command run. The hook runs as a process of its
    /// own, so that its processor time does not hold that of the tests beside this one.
    /// </summary>
    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [MemberData(nameof(LongLines))]
    public void ALongLine_IsJudgedInTime(string what, string line)
    {
        using var session = new TempRepo();
        session.Git.Run("checkout", "-q", "-B", "develop");
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "sforge.exe"), ["hook", "claude", "pre-tool-use"])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        using var hook = Process.Start(info)!;
        hook.StandardInput.Write(HookInput(line, session.Root));
        hook.StandardInput.Close();
        var output = hook.StandardOutput.ReadToEnd();
        hook.WaitForExit();

        Assert.Equal(0, hook.ExitCode);
        Assert.Equal(!what.StartsWith("60", StringComparison.Ordinal), output.Contains("\"ask\""));
        Assert.InRange(hook.TotalProcessorTime, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    [Theory]
    [Trait("AC", "guard.other-repo")]
    [InlineData("")]
    [InlineData("x=1; ")]
    public void ALineWithTooManyFolders_Asks(string start)
    {
        var folders = Enumerable.Range(0, 9).Select(i => _root.CreateSubdirectory($"r{i}").Name).ToList();
        var read = new List<string?>();

        var findings = Findings(start + string.Join("; ", folders.Select(f => $"git -C ../{f} push origin feat/x")), "C", ShellKind.Bash, read);

        Assert.Contains(findings, f => f.Reason.Contains("folders"));
        Assert.InRange(read.Count, 1, 6);
    }

    private static string HookInput(string command, string cwd) => new JsonObject
    {
        ["hook_event_name"] = "PreToolUse",
        ["tool_name"] = "Bash",
        ["tool_input"] = new JsonObject { ["command"] = command },
        ["cwd"] = cwd,
    }.ToJsonString();

    /// <summary>The reason the hook asks with for a command of <paramref name="cwd"/>, or null when it lets it run.</summary>
    private static string? Ask(string command, string cwd) =>
        ClaudeHooks.PreToolUse(HookInput(command, cwd)) is { } output
            ? JsonNode.Parse(output)!["hookSpecificOutput"]!["permissionDecisionReason"]!.GetValue<string>()
            : null;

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

    /// <summary>
    /// Bash 5.3 ends the here-document of a $(...) at a line that starts with the end word and holds the closing sign. A
    /// reader that looks for the next proper end takes the push for text of the message.
    /// </summary>
    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("git commit -m \"$(cat <<'EOF'\nfix: a\nEOF)\" && {push} && gh pr create --body \"$(cat <<'EOF'\nbody\nEOF\n)\"")]
    [InlineData("cd {B} && git commit -m \"$(cat <<'END'\nfix\nENDPOINT) x\" ; {push} ; echo \"\nEND\n)\"")]
    public void APushBehindAHereDocument_IsNotTakenForItsText(string line)
    {
        Assert.True(Asks(line.Replace("{push}", "git push origin main"), onDevelop: "C"));
        Assert.True(Asks(line.Replace("{push}", "git push"), onDevelop: "A"));
    }

    [Theory]
    [Trait("AC", "guard.leaves-session-repo")]
    [InlineData("pushd -n {B} && git push", ShellKind.Bash)]
    [InlineData("pushd -n {B} >/dev/null && git push", ShellKind.Bash)]
    [InlineData("git --git-dir={A}/.git -C \"{Bw}\" push", ShellKind.PowerShell)]
    [InlineData("git --git-dir={A}/.git -C '{Bq}' push", ShellKind.Bash)]
    [InlineData("git --work-tree {A} -C '{Bq}' push origin HEAD", ShellKind.Bash)]
    [InlineData("cd {B} &>$null; git push", ShellKind.PowerShell)]
    [InlineData("git -C {A}/.git --bare -C '{Bq}' push", ShellKind.Bash)]
    public void AnOptionThatKeepsThePushInTheSessionsRepository_Counts(string command, ShellKind shell) =>
        Assert.True(Asks(command, onDevelop: "A", shell));

    [Fact]
    [Trait("AC", "guard.leaves-session-repo")]
    public void AFolderThatCannotBeEntered_LeavesThePushInTheSessionsFolder()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var closed = new DirectoryInfo(Folder("B"));
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadAndExecute, AccessControlType.Deny);
        var access = closed.GetAccessControl();
        access.AddAccessRule(rule);
        closed.SetAccessControl(access);
        try
        {
            Assert.True(Asks("cd {B}; git push", onDevelop: "A"));
            Assert.True(Asks("cd {B}; git push origin HEAD", onDevelop: "A"));

            // The second cd fails too in a shell that stayed in A.
            _root.CreateSubdirectory("deep");
            Assert.True(Asks("cd {B}; cd ../deep; git push", onDevelop: "A"));
        }
        finally
        {
            access.RemoveAccessRule(rule);
            closed.SetAccessControl(access);
        }
    }

    /// <summary>The rules lose the last push behind the odd quote and see the two in the text instead.</summary>
    [Fact]
    [Trait("AC", "guard.leaves-session-repo")]
    public void AMessageThatNamesPushes_DoesNotHideTheOneThatRuns()
    {
        const string Line = "git commit -m \"$(cat <<'EOF'\ndocs: say \"hi\ngit push origin feat/x\ngit push origin feat/y\nEOF\n)\" && ";

        Assert.True(Asks(Line + "git push origin main", onDevelop: "C"));
        Assert.True(Asks(Line + "git push", onDevelop: "A"));
        Assert.False(Asks(Line + "git push", onDevelop: "C"));
    }

    /// <summary>A folder that holds several repositories is itself none: a push there does nothing.</summary>
    [Theory]
    [Trait("AC", "guard.other-repo")]
    [InlineData("cd {repo} && python gen.py && git add . && git push")]
    [InlineData("cd {repo} && git commit -F - <<'EOF'\nfix: a\nEOF\ngit push")]
    [InlineData("(cd {repo} && git push)")]
    public void ASessionOutsideEveryRepository_AsksOnlyForTheNamedOne(string line)
    {
        using var other = new TempRepo();
        line = line.Replace("{repo}", other.Root.Replace('\\', '/'));

        Assert.Contains("Pushes the current branch", Ask(line, _root.FullName));
        other.Git.Run("checkout", "-q", "-b", "feat/b");
        Assert.Null(Ask(line, _root.FullName));
    }

    /// <summary>Git pushes from a .git folder and from a bare repository too, which have no top folder.</summary>
    [Fact]
    [Trait("AC", "guard.other-repo")]
    public void ARepositoryWithoutATopFolder_IsNotKnown()
    {
        using var session = new TempRepo();
        using var other = new TempRepo();
        File.WriteAllText(SforgeConfig.PathFor(session.Root), """{ "version": 1, "baseBranch": "dev" }""");
        session.Git.Run("checkout", "-q", "-b", "feat/a");
        var git = other.Root.Replace('\\', '/') + "/.git";

        foreach (var push in new[] { $"git -C {git} push", $"cd {git} && git push", $"git -C {git} push origin HEAD", $"git -C {git} push origin dev" })
        {
            Assert.Contains("git-push-protected", Ask(push, session.Root));
        }

        Assert.Null(Ask($"git -C {git} push origin feat/b", session.Root));
        Assert.Contains("git-push-protected", Ask("git push", Path.Combine(other.Root, ".git")));
    }

    [Fact]
    [Trait("AC", "guard.cli")]
    public void TheGuardCommand_TakesARelativeFolder()
    {
        using var session = new TempRepo();
        session.Git.Run("checkout", "-q", "-b", "feat/a");
        Directory.CreateDirectory(Path.Combine(session.Root, "sub"));
        using var output = new StringWriter();

        var exit = Program.Run(
            ["guard", "--cwd", "sub", "--command", "cd .. && git push"], TextReader.Null, output, TextWriter.Null, session.Root);

        Assert.True(exit == 0, output.ToString());
    }
}
