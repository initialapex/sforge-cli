using System.Text.Json.Nodes;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>The Progress counts of each workshop in <c>sforge list --json</c>, for the app's list row.</summary>
public class ListProgressTests
{
    [Fact]
    [Trait("AC", "list-progress.counts")]
    public void List_GivesProgressCounts_AndTheWorkCountsOfAStudy()
    {
        using var w = new StudyWorkspace();
        var study = w.Start("study", "sample");
        foreach (var text in new[] { "Read the parser", "Run the tests", "Check the log" })
        {
            Assert.Equal(0, StudyWorkspace.Run(study, "progress", "add", text).Code);
        }

        Assert.Equal(0, StudyWorkspace.Run(study, "progress", "set", "4.1", "done").Code);
        Assert.Equal(0, StudyWorkspace.Run(study, "progress", "set", "4.2", "na", "--note", "not needed").Code);
        var feat = w.Start("feat", "x");
        Assert.Equal(0, StudyWorkspace.Run(feat, "progress", "set", "1.1", "done").Code);

        var outcome = TaskService.List(w.Repo.Root);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var workshops = MeetingWorkshop.DataOf(outcome)["workshops"]!.AsArray().Select(n => n!.AsObject()).ToList();
        var listedStudy = workshops.Single(o => o["type"]!.GetValue<string>() == "study");
        var listedFeat = workshops.Single(o => o["type"]!.GetValue<string>() == "feat");

        // The fixture study has 9 playbook steps plus 3 of its own; the feat has 5 playbook steps.
        AssertProgress(listedStudy, closed: 2, total: 12);
        var work = Assert.IsType<JsonObject>(listedStudy["progress"]!["work"]);
        Assert.Equal(2, work["closed"]!.GetValue<int>());
        Assert.Equal(3, work["total"]!.GetValue<int>());

        AssertProgress(listedFeat, closed: 1, total: 5);
        Assert.Null(listedFeat["progress"]!["work"]);
    }

    [Fact]
    [Trait("AC", "list-progress.counts")]
    public void List_AddsProgressAfterTheOldFields()
    {
        using var w = new StudyWorkspace();
        w.Start("study", "sample");

        var outcome = TaskService.List(w.Repo.Root);

        var workshop = Assert.Single(MeetingWorkshop.DataOf(outcome)["workshops"]!.AsArray())!.AsObject();
        Assert.Equal(
            ["id", "title", "type", "phase", "branch", "path", "state", "stateUpdatedAt", "sessions", "progress"],
            workshop.Select(f => f.Key));
    }

    private static void AssertProgress(JsonObject workshop, int closed, int total)
    {
        var progress = Assert.IsType<JsonObject>(workshop["progress"]);
        Assert.Equal(closed, progress["closed"]!.GetValue<int>());
        Assert.Equal(total, progress["total"]!.GetValue<int>());
    }
}
