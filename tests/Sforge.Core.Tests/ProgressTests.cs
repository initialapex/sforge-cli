using Sforge.Core.Setup;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class ProgressTests
{
    private const string Playbook =
        """
        # Playbook: feat

        **Lead text.**

        ## Spec

        1. Run phase `start` (skip when resuming).
        2. Read the code
           and the feature map.
        3. Run phase `spec-gate`.

        ## Target

        4. Phase `target`: n/a: nothing to lock.

        **Reply:** what you built.
        """;

    private const string StartPhase =
        """
        # Phase: start

        1. Start the workshop:
           ```
           sforge start --type <type>
           ```
           A hotfix also needs a version.
        2. Write Goal.

        Done when: the Goal is written.
        """;

    private static string MakePlugin()
    {
        var root = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "plugin");
        var forge = Path.Combine(root, "skills", "forge");
        Directory.CreateDirectory(Path.Combine(forge, "playbooks"));
        Directory.CreateDirectory(Path.Combine(forge, "phases"));
        File.WriteAllText(Path.Combine(forge, "playbooks", "feat.md"), Playbook);
        File.WriteAllText(Path.Combine(forge, "phases", "start.md"), StartPhase);
        File.WriteAllText(Path.Combine(forge, "phases", "spec-gate.md"), "1. Run the gate.\n");
        return root;
    }

    [Fact]
    public void Playbook_IsCopiedVerbatimWithPhasesExpanded()
    {
        var steps = ProgressList.FromPlaybook(Path.Combine(MakePlugin(), "skills", "forge", "playbooks", "feat.md"));

        Assert.Equal(["1", "1.1", "1.2", "2", "3", "3.1", "4"], steps.Select(s => s.Id));
        Assert.Equal("Read the code and the feature map.", steps.Single(s => s.Id == "2").Text);
        Assert.Equal("Start the workshop: A hotfix also needs a version.", steps.Single(s => s.Id == "1.1").Text);
        Assert.Equal(1, steps.Single(s => s.Id == "3.1").Depth);
    }

    [Fact]
    public void RenderAndParse_RoundTrip()
    {
        var steps = new List<ProgressStep>
        {
            new("1", 0, StepStatus.Done, "Run phase `start`.", null),
            new("1.1", 1, StepStatus.NotApplicable, "Start the workshop.", "n/a: resumed"),
            new("2", 0, StepStatus.Doing, "Read the code: all of it.", null),
        };

        var parsed = ProgressList.Parse(ProgressList.Render(steps));

        Assert.Equal(steps, parsed);
    }

    [Fact]
    public void StartWritesProgress_AndSetChangesOneStep()
    {
        using var repo = new TempRepo();
        SetupService.Run(new SetupOptions(repo.Root, null, false));
        var plugin = MakePlugin();
        var started = TaskService.Start(new StartOptions(repo.Root, "feat", "x", null, null, DateTimeOffset.UnixEpoch, plugin));
        var worktree = Path.Combine(repo.Root, ".claude", "worktrees", "19700101-x");
        Assert.Contains("7 steps", started.Message);

        Assert.Equal(ExitCodes.Ok, WorkshopCommands.SetProgress(worktree, "1.1", "done", null).ExitCode);
        Assert.Equal(ExitCodes.Error, WorkshopCommands.SetProgress(worktree, "4", "na", null).ExitCode);
        Assert.Equal(ExitCodes.Ok, WorkshopCommands.SetProgress(worktree, "4", "na", "nothing to lock").ExitCode);
        Assert.Equal(ExitCodes.Error, WorkshopCommands.SetProgress(worktree, "9", "done", null).ExitCode);

        var show = WorkshopCommands.ShowProgress(worktree);
        Assert.StartsWith("2/7 steps closed. Next: 1 Run phase `start`", show.Message);
        var text = File.ReadAllText(new Workshop(worktree).ReqPath);
        Assert.Contains("  - [x] 1.1 Start the workshop", text);
        Assert.Contains("- [-] 4 Phase `target`: n/a: nothing to lock. — n/a: nothing to lock", text);
    }

    [Fact]
    public void TheRealPlaybooks_ProduceStepsForEveryType()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && dir.Name != "sforge-cli")
        {
            dir = dir.Parent;
        }

        var forge = dir?.Parent is null ? null : Path.Combine(dir.Parent.FullName, "sforge", "skills", "forge");
        if (forge is null || !Directory.Exists(forge))
        {
            return;
        }

        foreach (var type in TaskTypes.All)
        {
            var steps = ProgressList.FromPlaybook(Path.Combine(forge, "playbooks", type.ToKey() + ".md"));
            Assert.True(steps.Count >= 10, $"{type.ToKey()} has only {steps.Count} steps.");
            Assert.Contains(steps, s => s.Depth == 1);
            Assert.Equal(steps.Count, ProgressList.Parse(ProgressList.Render(steps)).Count);
        }
    }
}
