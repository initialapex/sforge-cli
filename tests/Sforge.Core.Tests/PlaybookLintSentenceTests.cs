using Sforge.Core.Lint;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>lint playbooks checks the first sentences that Progress keeps (decision 13a).</summary>
public class PlaybookLintSentenceTests
{
    /// <summary>Every playbook runs every shared phase, one numbered step each; the study adds its own phases.</summary>
    private static string Playbook(TaskType type, string extra = "")
    {
        var lines = PlaybookLint.SharedPhases.Select((p, k) => $"{k + 1}. Run phase `{p}`.").ToList();
        if (type == TaskType.Study)
        {
            lines.Add("20. Phase `plan`: plan your steps.");
            lines.Add("21. Phase `work`: work your steps.");
            lines.Add("22. Phase `report`: write the report.");
        }

        return "# Playbook\n\n" + string.Join("\n", lines) + "\n" + extra;
    }

    private static string MakePlugin(Func<TaskType, string> playbook, Func<string, string>? phase = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N")[..8], "plugin");
        var forge = Path.Combine(root, "skills", "forge");
        Directory.CreateDirectory(Path.Combine(forge, "phases"));
        Directory.CreateDirectory(Path.Combine(forge, "playbooks"));
        File.WriteAllText(Path.Combine(forge, "SKILL.md"), "The forge skill.");
        foreach (var name in PlaybookLint.SharedPhases)
        {
            File.WriteAllText(Path.Combine(forge, "phases", name + ".md"), phase?.Invoke(name) ?? $"# Phase: {name}\n\n1. Do the {name} work.\n");
        }

        foreach (var type in TaskTypes.All)
        {
            File.WriteAllText(Path.Combine(forge, "playbooks", type.ToKey() + ".md"), playbook(type));
        }

        return root;
    }

    /// <summary>A sentence of exactly <paramref name="length"/> characters, ending with a period.</summary>
    private static string Sentence(int length) => new string('a', length - 1) + ".";

    [Fact]
    [Trait("AC", "lint.first-sentence-marker")]
    public void ARunPhaseAfterTheFirstSentence_IsReported()
    {
        var consistent = PlaybookLint.Run(MakePlugin(t => Playbook(t)));
        Assert.True(consistent.ExitCode == ExitCodes.Ok, consistent.Message);

        var outcome = PlaybookLint.Run(MakePlugin(t =>
            t == TaskType.Feat ? Playbook(t, "30. Prepare the work. Run phase `verify`.\n") : Playbook(t)));

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("playbooks/feat.md", outcome.Message);
        Assert.Contains("30", outcome.Message);
        Assert.Contains("`verify`", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lint.first-sentence-marker")]
    public void AStudyWorkStepNamingItsPhaseAfterTheFirstSentence_IsReported()
    {
        var outcome = PlaybookLint.Run(MakePlugin(t => t == TaskType.Study
            ? Playbook(t).Replace("21. Phase `work`: work your steps.", "21. Do the work. Phase `work`: work your steps.")
            : Playbook(t)));

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("study.md", outcome.Message);
        Assert.Contains("`work`", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lint.first-sentence-length")]
    public void APlaybookStepOverTheCap_IsReported()
    {
        var atCap = PlaybookLint.Run(MakePlugin(t =>
            t == TaskType.Feat ? Playbook(t, $"30. {Sentence(200)} More text.\n") : Playbook(t)));
        Assert.True(atCap.ExitCode == ExitCodes.Ok, atCap.Message);

        var outcome = PlaybookLint.Run(MakePlugin(t =>
            t == TaskType.Feat ? Playbook(t, $"30. {Sentence(201)} More text.\n") : Playbook(t)));

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("playbooks/feat.md", outcome.Message);
        Assert.Contains("30", outcome.Message);
        Assert.Contains("201", outcome.Message);
        Assert.Contains("200", outcome.Message);
    }

    [Fact]
    [Trait("AC", "lint.first-sentence-length")]
    public void ARunPhaseStepOverTheCap_IsReported_AndAPhaseNoPlaybookRuns_IsNot()
    {
        var outcome = PlaybookLint.Run(MakePlugin(
            t => Playbook(t),
            name => name == "verify" ? $"# Phase: verify\n\n1. Brief the verifier.\n2. {Sentence(201)} More.\n" : $"1. Do the {name} work.\n"));

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("phases/verify.md", outcome.Message);
        Assert.Contains("201", outcome.Message);

        // close is named in every playbook only as "run phase `close`" in lower case, so no playbook expands it.
        var notRun = PlaybookLint.Run(MakePlugin(
            t => Playbook(t).Replace("Run phase `close`.", "After the merge: run phase `close`."),
            name => name == "close" ? $"# Phase: close\n\n1. {Sentence(201)} More.\n" : $"1. Do the {name} work.\n"));

        Assert.True(notRun.ExitCode == ExitCodes.Ok, notRun.Message);
    }
}
