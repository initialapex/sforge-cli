namespace Sforge.Core.Tests;

/// <summary><c>sforge check report</c> and the gate of <c>sforge phase set report</c> in a study.</summary>
public class CheckReportTests
{
    /// <summary>A study whose steps before the report step are closed (the later ones stay open) and whose report passes.</summary>
    private static string ReadyStudy(StudyWorkspace w)
    {
        var worktree = w.Start("study", "sample");
        StudyWorkspace.CloseStepsBeforeReport(worktree);
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report());
        return worktree;
    }

    private static (int Code, string Error) Check(string worktree)
    {
        var (code, _, error) = StudyWorkspace.Run(worktree, "check", "report");
        return (code, error);
    }

    private static void AssertFails(string worktree, params string[] named)
    {
        var (code, error) = Check(worktree);
        Assert.Equal(1, code);
        foreach (var text in named)
        {
            Assert.Contains(text, error);
        }
    }

    [Fact]
    [Trait("AC", "check-report.pass")]
    public void AReadyReport_Passes()
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);

        var (code, error) = Check(worktree);

        Assert.True(code == 0, error);
    }

    [Fact]
    [Trait("AC", "check-report.problems")]
    public void AnOpenStepBeforeTheReport_IsNamed()
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        Assert.Equal(0, StudyWorkspace.Run(worktree, "progress", "set", "4.1", "todo").Code);

        AssertFails(worktree, "4.1");
    }

    [Fact]
    [Trait("AC", "check-report.problems")]
    public void AMissingReport_IsNamed()
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        File.Delete(StudyWorkspace.ReportPath(worktree));

        AssertFails(worktree, "report.html");
    }

    [Theory]
    [Trait("AC", "check-report.problems")]
    [InlineData("")]
    [InlineData("""<section id="summary" data-summary>  </section>""")]
    [InlineData("""<!-- <section data-summary><p>Only an example.</p></section> -->""")]
    public void ASummaryWithoutText_IsReported(string summary)
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(summary: summary));

        AssertFails(worktree, "summary");
    }

    [Theory]
    [Trait("AC", "check-report.problems")]
    [InlineData("""data-finding="F1" data-severity="high" """, """data-finding="F1" """)]
    [InlineData("""data-severity="high" """, """data-severity="critical" """)]
    public void AFindingWithoutAValidSeverity_IsNamed(string from, string to)
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        var finding = StudyWorkspace.GoodFinding.Replace(from.Trim(), to.Trim());
        Assert.NotEqual(StudyWorkspace.GoodFinding, finding);
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(findings: finding + StudyWorkspace.SecondFinding));

        AssertFails(worktree, "F1");
    }

    [Fact]
    [Trait("AC", "check-report.problems")]
    public void AFindingWhoseEvidenceIsOnlyInTheNextFinding_IsNamed()
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        var bare = """<article class="finding" data-finding="F1" data-severity="low"><h3>No proof</h3><div class="body"><p>Claimed only.</p></div></article>""";
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(findings: bare + StudyWorkspace.SecondFinding));

        var (code, error) = Check(worktree);

        Assert.Equal(1, code);
        Assert.Contains("F1", error);
        Assert.DoesNotContain("F2", error);
    }

    [Fact]
    [Trait("AC", "check-report.problems")]
    public void AnEvidenceOfAnUnknownKind_IsNamed()
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        var finding = StudyWorkspace.GoodFinding.Replace("""data-evidence="file" """.Trim(), """data-evidence="note" """.Trim());
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(findings: finding + StudyWorkspace.SecondFinding));

        AssertFails(worktree, "F1");
    }

    [Theory]
    [Trait("AC", "check-report.problems")]
    [InlineData("")]
    [InlineData("""data-report-kind="poem" """)]
    public void AMissingOrUnknownKind_IsReported(string kind)
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(kind: kind));

        AssertFails(worktree, "kind");
    }

    [Fact]
    [Trait("AC", "check-report.problems")]
    public void AFindingInsideAComment_IsIgnored()
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        var example = """<!-- <article data-finding="F9" data-severity="low"><p>Template example without evidence.</p></article> -->""";
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report(findings: example + StudyWorkspace.GoodFinding));

        var (code, error) = Check(worktree);

        Assert.True(code == 0, error);
    }

    [Fact]
    [Trait("AC", "check-report.problems")]
    public void CheckReport_InAFeat_IsRefused()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("feat", "x");
        StudyWorkspace.WriteReport(worktree, StudyWorkspace.Report());

        AssertFails(worktree, "study");
    }

    [Fact]
    [Trait("AC", "check-report.phase-gate")]
    public void PhaseSetReport_RefusesAFailingReport()
    {
        using var w = new StudyWorkspace();
        var worktree = w.Start("study", "sample");
        StudyWorkspace.CloseStepsBeforeReport(worktree);
        Assert.Equal(0, StudyWorkspace.Run(worktree, "phase", "set", "work").Code);

        var (code, _, error) = StudyWorkspace.Run(worktree, "phase", "set", "report");

        Assert.Equal(1, code);
        Assert.Contains("report.html", error);
        Assert.Equal("work", StudyWorkspace.Req(worktree).Phase);
    }

    [Fact]
    [Trait("AC", "check-report.phase-gate")]
    public void PhaseSetReport_AcceptsAPassingReport()
    {
        using var w = new StudyWorkspace();
        var worktree = ReadyStudy(w);
        Assert.Equal(0, StudyWorkspace.Run(worktree, "phase", "set", "work").Code);

        var (code, _, error) = StudyWorkspace.Run(worktree, "phase", "set", "report");

        Assert.True(code == 0, error);
        Assert.Equal("report", StudyWorkspace.Req(worktree).Phase);
    }
}
