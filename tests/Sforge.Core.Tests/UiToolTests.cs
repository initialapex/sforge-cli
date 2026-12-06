using Sforge.Ui;

namespace Sforge.Core.Tests;

/// <summary>
/// Drives the WPF test app through the UI tool. Needs an interactive desktop: a window appears while it runs.
/// Filter it out with --filter "Category!=Desktop" where no desktop exists.
/// </summary>
[Trait("Category", "Desktop")]
public sealed class UiToolTests : IDisposable
{
    private readonly string _session = Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N"), "ui-session.json");

    private static string TestApp
    {
        get
        {
            // <tests>/Sforge.Core.Tests/bin/<configuration>/net10.0-windows/ -> <tests>/Sforge.UiTestApp/bin/<configuration>/...
            var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            var configuration = output.Parent!.Name;
            var tests = output.Parent!.Parent!.Parent!.Parent!;
            return Path.Combine(tests.FullName, "Sforge.UiTestApp", "bin", configuration, "net10.0-windows", "Sforge.UiTestApp.exe");
        }
    }

    public void Dispose() => UiTool.Close(_session);

    [Fact]
    public void TheAppIsDrivenByAutomationIdFromLaunchToClose()
    {
        Assert.True(File.Exists(TestApp), $"Build the test app first: {TestApp}");

        var launch = UiTool.Launch(_session, TestApp, null, null, TimeSpan.FromSeconds(20));
        Assert.True(launch.ExitCode == ExitCodes.Ok, launch.Message);
        Assert.Contains("sforge UI test app", launch.Message);

        // A second launch while the first app runs is refused.
        Assert.Contains("still running", UiTool.Launch(_session, TestApp, null, null, TimeSpan.FromSeconds(5)).Message);

        Assert.Equal(ExitCodes.Ok, UiTool.Doctor(_session).ExitCode);
        var tree = UiTool.Tree(_session, null, 6).Message;
        Assert.Contains("#NameBox", tree);
        Assert.Contains("#GreetButton \"Greet\"", tree);
        Assert.Contains("#DisabledButton \"Disabled\" [disabled]", tree);

        Assert.Equal(ExitCodes.Ok, UiTool.Type(_session, "NameBox", "Scott").ExitCode);
        Assert.Equal("Scott", UiTool.Read(_session, "NameBox").Message);

        Assert.Equal(ExitCodes.Ok, UiTool.Select(_session, "ColorBox", "Green").ExitCode);
        Assert.Equal("Green", UiTool.Read(_session, "ColorBox").Message);

        Assert.Equal("Off", UiTool.Read(_session, "AgreeBox").Message);
        UiTool.Click(_session, "AgreeBox");
        Assert.Equal("On", UiTool.Read(_session, "AgreeBox").Message);

        // The greeting appears asynchronously: wait for it instead of sleeping.
        Assert.Equal(ExitCodes.Ok, UiTool.Click(_session, "GreetButton").ExitCode);
        var greeting = UiTool.Wait(_session, "GreetingText", @"^Hello, Scott \(Green\)$", TimeSpan.FromSeconds(5));
        Assert.True(greeting.ExitCode == ExitCodes.Ok, greeting.Message);

        Assert.Contains("disabled", UiTool.Click(_session, "DisabledButton").Message);
        Assert.Contains("No control with AutomationId 'Missing'", UiTool.Click(_session, "Missing").Message);

        var shot = Path.Combine(Path.GetDirectoryName(_session)!, "window.png");
        Assert.Equal(ExitCodes.Ok, UiTool.Screenshot(_session, shot, null).ExitCode);
        Assert.True(new FileInfo(shot).Length > 1000);

        Assert.Equal(ExitCodes.Ok, UiTool.Close(_session).ExitCode);
        Assert.Contains("Launch it first", UiTool.Doctor(_session).Message);
    }
}
