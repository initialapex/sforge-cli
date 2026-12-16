using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary><c>sforge progress add "&lt;text&gt;" [--after &lt;id&gt;]</c>: a study's own steps under the work step (step 4 here).</summary>
public class ProgressAddTests
{
    private static string AddId(string worktree, string text, params string[] extra)
    {
        var result = StudyWorkspace.RunJson(worktree, ["progress", "add", text, .. extra]);
        Assert.True(result["exitCode"]!.GetValue<int>() == 0, result["message"]?.GetValue<string>());
        return result["data"]!["id"]!.GetValue<string>();
    }

    /// <summary>The ids of the work step's sub-steps in Progress order.</summary>
    private static List<string> WorkSubSteps(string worktree) =>
        StudyWorkspace.Steps(worktree).Where(s => s.Id.StartsWith("4.", StringComparison.Ordinal)).Select(s => s.Id).ToList();

    [Fact]
    [Trait("AC", "progress-add.append")]
    public void Add_AppendsSubStepsUnderTheWorkStep()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "sample");

        Assert.Equal("4.1", AddId(worktree, "Read the parser"));
        Assert.Equal("4.2", AddId(worktree, "Run the tests"));

        var steps = StudyWorkspace.Steps(worktree);
        Assert.Equal(["1", "1.1", "1.2", "2", "3", "4", "4.1", "4.2", "5", "6", "7"], steps.Select(s => s.Id));
        var first = steps.Single(s => s.Id == "4.1");
        Assert.Equal("Read the parser", first.Text);
        Assert.Equal(1, first.Depth);
        Assert.Equal(StepStatus.Todo, first.Status);
        Assert.Equal("Run the tests", steps.Single(s => s.Id == "4.2").Text);
    }

    [Fact]
    [Trait("AC", "progress-add.append")]
    public void ADroppedStep_StaysAsNotApplicableWithItsNote()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "sample");
        AddId(worktree, "Read the parser");

        Assert.Equal(0, StudyWorkspace.Run(worktree, "progress", "set", "4.1", "na", "--note", "not needed").Code);

        var step = StudyWorkspace.Steps(worktree).Single(s => s.Id == "4.1");
        Assert.Equal(StepStatus.NotApplicable, step.Status);
        Assert.Contains("not needed", step.Note);
    }

    [Fact]
    [Trait("AC", "progress-add.after")]
    public void AddAfter_TakesTheNextFreeNumber_AndKeepsTheOtherIds()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "sample");
        AddId(worktree, "Read the parser");
        AddId(worktree, "Run the tests");

        Assert.Equal("4.3", AddId(worktree, "Check the log", "--after", "4.1"));
        Assert.Equal(["4.1", "4.3", "4.2"], WorkSubSteps(worktree));
        Assert.Equal("Check the log", StudyWorkspace.Steps(worktree).Single(s => s.Id == "4.3").Text);

        Assert.Equal("4.4", AddId(worktree, "First", "--after", "4"));
        Assert.Equal(["4.4", "4.1", "4.3", "4.2"], WorkSubSteps(worktree));
        Assert.Equal("Read the parser", StudyWorkspace.Steps(worktree).Single(s => s.Id == "4.1").Text);
        Assert.Equal("Run the tests", StudyWorkspace.Steps(worktree).Single(s => s.Id == "4.2").Text);
    }

    [Theory]
    [Trait("AC", "progress-add.after")]
    [InlineData("9.9")]
    [InlineData("2")]
    public void AddAfter_AStepOutsideTheWorkStep_IsRefused(string after)
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "sample");
        AddId(worktree, "Read the parser");
        var before = File.ReadAllText(new Workshop(worktree).ReqPath);

        var (code, _, error) = StudyWorkspace.Run(worktree, "progress", "add", "Misplaced", "--after", after);

        Assert.Equal(1, code);
        Assert.Contains(after, error);
        Assert.Equal(before, File.ReadAllText(new Workshop(worktree).ReqPath));
    }

    [Fact]
    [Trait("AC", "progress-add.refused")]
    public void Add_InAFeat_IsRefused()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("feat", "x");
        var before = File.ReadAllText(new Workshop(worktree).ReqPath);

        var (code, _, error) = StudyWorkspace.Run(worktree, "progress", "add", "My own step");

        Assert.Equal(1, code);
        Assert.Contains("study", error);
        Assert.Equal(before, File.ReadAllText(new Workshop(worktree).ReqPath));
    }

    [Fact]
    [Trait("AC", "progress-add.refused")]
    public void Add_InAStudyWithoutAWorkStep_NamesTheMissingStep()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "sample");
        var reqPath = new Workshop(worktree).ReqPath;
        File.WriteAllText(reqPath, File.ReadAllText(reqPath).Replace("Phase `work`:", "Work:"));
        var before = File.ReadAllText(reqPath);

        var (code, _, error) = StudyWorkspace.Run(worktree, "progress", "add", "My own step");

        Assert.Equal(1, code);
        Assert.Contains("phase `work`", error);
        Assert.Equal(before, File.ReadAllText(reqPath));
    }
}
