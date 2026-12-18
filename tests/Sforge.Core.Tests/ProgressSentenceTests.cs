using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>Progress keeps only the first sentence of each playbook step (decision 13a).</summary>
public class ProgressSentenceTests
{
    private static string MakePlugin(string feat, params (string Name, string Text)[] phases)
    {
        var root = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "plugin");
        var forge = Path.Combine(root, "skills", "forge");
        Directory.CreateDirectory(Path.Combine(forge, "playbooks"));
        Directory.CreateDirectory(Path.Combine(forge, "phases"));
        File.WriteAllText(Path.Combine(forge, "playbooks", "feat.md"), feat);
        foreach (var (name, text) in phases)
        {
            File.WriteAllText(Path.Combine(forge, "phases", name + ".md"), text);
        }

        return root;
    }

    private static List<ProgressStep> Steps(string plugin) =>
        ProgressList.FromPlaybook(Path.Combine(plugin, "skills", "forge", "playbooks", "feat.md"));

    private static string TextOf(List<ProgressStep> steps, string id) => steps.Single(s => s.Id == id).Text;

    [Fact]
    [Trait("AC", "progress-sentence.cut")]
    public void EachStep_KeepsItsFirstSentence()
    {
        const string playbook =
            """
            # Playbook: feat

            1. Run phase `start`.
            2. Read the code
               and the feature map. Check the history.
            3. Is it done? Then go on.
            4. Stop! Do nothing else.
            5. Write Goal
            """;

        var steps = Steps(MakePlugin(playbook));

        Assert.Equal("Read the code and the feature map.", TextOf(steps, "2"));
        Assert.Equal("Is it done?", TextOf(steps, "3"));
        Assert.Equal("Stop!", TextOf(steps, "4"));
        Assert.Equal("Write Goal", TextOf(steps, "5"));
    }

    [Fact]
    [Trait("AC", "progress-sentence.ignored-marks")]
    public void MarksInsideBackticksOrParenthesesOrBeforeAWord_DoNotEndTheSentence()
    {
        const string playbook =
            """
            # Playbook: feat

            1. Set `version` in `.sforge.json`. Then commit.
            2. Check it (for example v1.2. or 2.0) first. Later.
            3. Read `data.worktree` now. Later.
            4. Run `sforge pr body.` once. Later.
            """;

        var steps = Steps(MakePlugin(playbook));

        Assert.Equal("Set `version` in `.sforge.json`.", TextOf(steps, "1"));
        Assert.Equal("Check it (for example v1.2. or 2.0) first.", TextOf(steps, "2"));
        Assert.Equal("Read `data.worktree` now.", TextOf(steps, "3"));
        Assert.Equal("Run `sforge pr body.` once.", TextOf(steps, "4"));
    }

    [Fact]
    [Trait("AC", "progress-sentence.block-boundary")]
    public void AFencedBlockOrANestedList_EndsTheFirstSentence()
    {
        const string playbook =
            """
            # Playbook: feat

            1. Run phase `start`.
            """;
        const string start =
            """
            # Phase: start

            1. Start the workshop:
               ```
               sforge start --type <type>
               ```
               A hotfix also needs a version.
            2. Open the PR by platform:
               - `github`: run gh. More.
               - `gitlab`: run glab.
            """;

        var steps = Steps(MakePlugin(playbook, ("start", start)));

        Assert.Equal("Start the workshop:", TextOf(steps, "1.1"));
        Assert.Equal("Open the PR by platform:", TextOf(steps, "1.2"));
    }

    [Fact]
    [Trait("AC", "progress-sentence.phase-expansion")]
    public void OnlyARunPhaseInTheFirstSentence_ExpandsThePhase()
    {
        const string playbook =
            """
            # Playbook: feat

            1. Run phase `spec-gate`. Then wait.
            2. Prepare. Run phase `target`.
            """;

        var steps = Steps(MakePlugin(
            playbook,
            ("spec-gate", "1. Run the gate. Read its output.\n2. Fix the problems.\n"),
            ("target", "1. Write the tests.\n")));

        Assert.Equal(["1", "1.1", "1.2", "2"], steps.Select(s => s.Id));
        Assert.Equal("Run phase `spec-gate`.", TextOf(steps, "1"));
        Assert.Equal("Run the gate.", TextOf(steps, "1.1"));
        Assert.Equal("Prepare.", TextOf(steps, "2"));
    }

    [Fact]
    [Trait("AC", "progress-sentence.start")]
    public void StartAndProgressInit_WriteFirstSentences()
    {
        const string playbook =
            """
            # Playbook: feat

            1. Run phase `start`. Skip it when resuming.
            2. Read the code. Check the history.
            """;
        using var repo = new TempRepo();
        repo.SetUpSforge();
        var plugin = MakePlugin(playbook, ("start", "1. Start the workshop. Use the CLI.\n"));

        var started = TaskService.Start(new StartOptions(repo.Root, "feat", "x", null, null, DateTimeOffset.UnixEpoch, plugin));
        Assert.Equal(ExitCodes.Ok, started.ExitCode);
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "19700101-x");
        var reqPath = new Workshop(worktree).ReqPath;

        AssertShortProgress(File.ReadAllText(reqPath));

        File.WriteAllText(reqPath, ReqDocument.ReplaceSection(File.ReadAllText(reqPath), "Progress", string.Empty));
        Assert.Equal(ExitCodes.Ok, WorkshopCommands.InitProgress(worktree, plugin).ExitCode);

        AssertShortProgress(File.ReadAllText(reqPath));

        static void AssertShortProgress(string req)
        {
            var progress = ReqDocument.Section(req, "Progress")?.Text ?? string.Empty;
            Assert.Contains("- [ ] 1 Run phase `start`.\n", progress.Replace("\r\n", "\n"));
            Assert.Contains("  - [ ] 1.1 Start the workshop.\n", progress.Replace("\r\n", "\n"));
            Assert.Contains("- [ ] 2 Read the code.\n", progress.Replace("\r\n", "\n"));
            Assert.DoesNotContain("Skip it", progress);
            Assert.DoesNotContain("Use the CLI", progress);
            Assert.DoesNotContain("Check the history", progress);
        }
    }
}
