using System.Text.Json.Nodes;
using Sforge.Core.Checks;

namespace Sforge.Core.Tests;

public class AutomationIdCheckTests
{
    private const string Window =
        """
        <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <StackPanel>
                <Button AutomationProperties.AutomationId="SaveButton" Content="Save" />
                <Button x:Name="CancelButton" Content="Cancel" />
                <TextBox Text="{Binding Name}" />
                <TextBlock Text="Not operable" />
                <ListBox>
                    <ListBox.ItemTemplate>
                        <DataTemplate>
                            <CheckBox Content="{Binding}" />
                        </DataTemplate>
                    </ListBox.ItemTemplate>
                </ListBox>
            </StackPanel>
        </Window>
        """;

    [Fact]
    public void ControlsWithoutAnId_AreReportedWithTheirLine()
    {
        var problems = AutomationIdCheck.Check("MainWindow.xaml", Window);

        Assert.Equal([("TextBox", 6), ("ListBox", 8)], problems.Select(p => (p.Control, p.Line)));
    }

    [Fact]
    public void OnlyTheChangedLines_AreChecked()
    {
        Assert.Equal(["TextBox"], AutomationIdCheck.Check("x.xaml", Window, new HashSet<int> { 6, 7 }).Select(p => p.Control));
        Assert.Empty(AutomationIdCheck.Check("x.xaml", Window, new HashSet<int> { 4 }));
    }

    [Fact]
    public void ChangedLines_ReadsZeroContextHunks()
    {
        const string diff = "diff --git a/x b/x\n@@ -3,0 +4,2 @@\n+a\n+b\n@@ -10 +12 @@\n-c\n+d\n@@ -20,3 +21,0 @@\n";
        Assert.Equal([4, 5, 12], AutomationIdCheck.ChangedLines(diff).Order());
    }

    [Fact]
    public void ExistingProjects_GetOnlyTheirNewControlsChecked()
    {
        using var repo = new TempRepo();
        repo.Commit(repo.Git, "MainWindow.xaml", Window, "add window");
        repo.Git.Run("branch", "-f", "develop", "main");

        // The old TextBox and ListBox are not reported; a new Button without an id is.
        File.WriteAllText(Path.Combine(repo.Root, "MainWindow.xaml"),
            Window.Replace("<TextBlock Text=\"Not operable\" />", "<TextBlock Text=\"Not operable\" />\n        <Button Content=\"New\" />"));

        var outcome = AutomationIdCheck.Run(repo.Root, "develop", all: false);

        Assert.Equal(ExitCodes.Error, outcome.ExitCode);
        Assert.Contains("MainWindow.xaml:8 <Button>", outcome.Message);
        Assert.DoesNotContain("<TextBox>", outcome.Message);
        Assert.Contains("<TextBox>", AutomationIdCheck.Run(repo.Root, "develop", all: true).Message);
    }

    [Fact]
    public void AfterEditHook_HandsProblemsBackOnlyForXaml()
    {
        using var repo = new TempRepo();
        var file = Path.Combine(repo.Root, "View.xaml");
        File.WriteAllText(file, Window);
        string Input(string path) => new JsonObject { ["tool_name"] = "Write", ["tool_input"] = new JsonObject { ["file_path"] = path } }.ToJsonString();

        var output = AutomationIdCheck.AfterEdit(Input(file));

        Assert.NotNull(output);
        var json = JsonNode.Parse(output)!;
        Assert.Equal("block", json["decision"]!.GetValue<string>());
        Assert.Contains("View.xaml:6 <TextBox>", json["reason"]!.GetValue<string>());
        Assert.Null(AutomationIdCheck.AfterEdit(Input(Path.Combine(repo.Root, "README.md"))));
    }
}
