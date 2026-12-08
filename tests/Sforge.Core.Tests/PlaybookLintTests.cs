using Sforge.Core.Lint;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class PlaybookLintTests
{
    /// <summary>The sforge plugin next to this repository, when the two are checked out side by side.</summary>
    private static string? RealPlugin()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && dir.Name != "sforge-cli")
        {
            dir = dir.Parent;
        }

        var plugin = dir?.Parent is null ? null : Path.Combine(dir.Parent.FullName, "sforge");
        return plugin is not null && Directory.Exists(Path.Combine(plugin, "skills", "forge")) ? plugin : null;
    }

    private static string MakePlugin(Func<TaskType, string> playbook)
    {
        var root = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "plugin");
        var forge = Path.Combine(root, "skills", "forge");
        Directory.CreateDirectory(Path.Combine(forge, "phases"));
        Directory.CreateDirectory(Path.Combine(forge, "playbooks"));
        File.WriteAllText(Path.Combine(forge, "SKILL.md"), "Use `principle-prove-it-works`.");
        Directory.CreateDirectory(Path.Combine(root, "skills", "principle-prove-it-works"));
        File.WriteAllText(Path.Combine(root, "skills", "principle-prove-it-works", "SKILL.md"), "x");
        foreach (var phase in PlaybookLint.SharedPhases)
        {
            File.WriteAllText(Path.Combine(forge, "phases", phase + ".md"), phase);
        }

        foreach (var type in TaskTypes.All)
        {
            File.WriteAllText(Path.Combine(forge, "playbooks", type.ToKey() + ".md"), playbook(type));
        }

        return root;
    }

    private static string AllPhases =>
        string.Join("\n", PlaybookLint.SharedPhases.Select(p => $"Run phase `{p}`."));

    [Fact]
    public void ConsistentPlaybooks_Pass() =>
        Assert.Equal(ExitCodes.Ok, PlaybookLint.Run(MakePlugin(_ => AllPhases)).ExitCode);

    [Fact]
    public void AMissingPhase_IsReported()
    {
        var outcome = PlaybookLint.Run(MakePlugin(t => t == TaskType.Perf ? AllPhases.Replace("phase `verify`", "verify") : AllPhases));

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("perf.md does not name phase `verify`", outcome.Message);
    }

    [Fact]
    public void AMissingPrinciple_IsReported()
    {
        var outcome = PlaybookLint.Run(MakePlugin(_ => AllPhases + "\nRead `principle-nonexistent`."));
        Assert.Contains("principle-nonexistent", outcome.Message);
    }

    [Fact]
    public void TheRealPlugin_IsConsistent()
    {
        var plugin = RealPlugin();
        if (plugin is null)
        {
            return;
        }

        var outcome = PlaybookLint.Run(plugin);
        Assert.True(outcome.ExitCode == ExitCodes.Ok, outcome.Message);
    }
}
