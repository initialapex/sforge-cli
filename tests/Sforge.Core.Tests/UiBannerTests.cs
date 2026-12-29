using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Sforge.Ui;

namespace Sforge.Core.Tests;

/// <summary>These tests look at the real screen, so nothing else may open windows meanwhile.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DesktopCollection
{
    public const string Name = "Desktop";
}

/// <summary>
/// The test banner of <c>sforge ui launch</c>, observed from outside: the built sforge.exe launches the WPF test app
/// and the tests look at the processes and windows that result. Needs an interactive desktop.
/// </summary>
[Collection(DesktopCollection.Name)]
[Trait("Category", "Desktop")]
public sealed class UiBannerTests : IDisposable
{
    private const string Chinese = "自動測試中，請不要操作滑鼠和鍵盤";
    private const string English = "Automated test in progress. Please do not use the mouse or keyboard.";

    private readonly TempRepo _repo = new();
    private readonly string _folder = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "sforge-tests", Guid.NewGuid().ToString("N"))).FullName;

    private string Session => Path.Combine(_folder, "ui-session.json");

    private static string Sforge => Path.Combine(AppContext.BaseDirectory, "sforge.exe");

    private static string TestApp
    {
        get
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            var tests = output.Parent!.Parent!.Parent!.Parent!;
            return Path.Combine(tests.FullName, "Sforge.UiTestApp", "bin", output.Parent!.Name, "net10.0-windows", "Sforge.UiTestApp.exe");
        }
    }

    public void Dispose()
    {
        UiTool.Close(Session);
        _repo.Dispose();
    }

    [Fact]
    [Trait("AC", "ui-banner.shown-after-launch")]
    public void Launch_ShowsTheBannerInAProcessOfItsOwn()
    {
        WriteConfig("""{ "version": 1, "developerLanguage": "zh-TW" }""");

        var (app, banner) = LaunchWithBanner();

        Assert.NotEqual(app, banner);
        Assert.Equal(Chinese, Native.Title(BannerWindow(banner)));

        Assert.DoesNotContain(Chinese, UiTool.Doctor(Session).Message);
        var tree = UiTool.Tree(Session, null, 6).Message;
        Assert.Contains("sforge UI test app", tree);
        Assert.DoesNotContain(Chinese, tree);
    }

    [Fact]
    [Trait("AC", "ui-banner.passive")]
    public void Banner_LetsMouseAndFocusThrough()
    {
        var (_, banner) = LaunchWithBanner();
        var window = BannerWindow(banner);

        const long topmost = 0x8, transparent = 0x20, toolWindow = 0x80, appWindow = 0x40000, noActivate = 0x08000000;
        var style = Native.GetWindowLongPtrW(window, -20);
        Assert.Equal(topmost | transparent | toolWindow | noActivate,
            style & (topmost | transparent | toolWindow | noActivate | appWindow));

        Assert.NotEqual(banner, Native.ProcessOf(Native.WindowFromPoint(new Native.Point(Native.PrimaryWidth / 4, 2))));
        Assert.NotEqual(banner, Native.ProcessOf(Native.GetForegroundWindow()));
    }

    [Fact]
    [Trait("AC", "ui-banner.primary-monitor")]
    public void Banner_CoversExactlyThePrimaryMonitor()
    {
        var (_, banner) = LaunchWithBanner();

        Assert.True(Native.GetWindowRect(BannerWindow(banner), out var bounds));

        Assert.Equal(new Native.Rect(0, 0, Native.PrimaryWidth, Native.PrimaryHeight), bounds);
    }

    [Fact]
    [Trait("AC", "ui-banner.translucent")]
    public void Banner_IsSeventyPercentOpaqueAndOpenInTheMiddle()
    {
        using var image = BannerImage.Paint(1440, 900, 1f, Chinese);

        // The frame is 10 wide on every edge; the text box hangs below the top edge in the center.
        foreach (var (x, y) in new[] { (100, 5), (100, 894), (5, 450), (1434, 450), (720, 13) })
        {
            var pixel = image.GetPixel(x, y);
            Assert.InRange(pixel.A, 178, 179);
            Assert.True(pixel.R > 200 && pixel.G < 20 && pixel.B < 20, $"({x},{y}) is {pixel}, not red.");
        }

        Assert.Equal(0, image.GetPixel(100, 12).A);
        Assert.Equal(0, image.GetPixel(720, 450).A);

        var text = Enumerable.Range(560, 320).SelectMany(x => Enumerable.Range(12, 36).Select(y => image.GetPixel(x, y)))
            .Where(p => p.G > 200).ToList();
        Assert.NotEmpty(text);
        Assert.All(text, p => Assert.InRange(p.A, 180, 254));
    }

    [Fact]
    [Trait("AC", "ui-banner.not-in-screenshot")]
    public void Screenshot_ShowsTheAppUnderTheBannerAndNotTheBanner()
    {
        var (app, banner) = LaunchWithBanner();
        BannerWindow(banner);

        // Top center: under the frame and the text of the banner.
        using (var process = Process.GetProcessById(app))
        {
            Assert.True(Native.SetWindowPos(process.MainWindowHandle, 0, Native.PrimaryWidth / 2 - 200, 0, 0, 0, 0x1 | 0x4));
        }

        Thread.Sleep(500);
        using var with = Screenshot("with.png");
        using (var process = Process.GetProcessById(banner))
        {
            process.Kill();
            process.WaitForExit();
        }

        Thread.Sleep(500);
        using var without = Screenshot("without.png");

        // The title bar: under the banner, and without a blinking caret.
        Assert.Equal(without.Size, with.Size);
        var differences = Enumerable.Range(20, with.Width - 40)
            .Sum(x => Enumerable.Range(2, 20).Count(y => with.GetPixel(x, y) != without.GetPixel(x, y)));
        Assert.Equal(0, differences);
    }

    [Fact]
    [Trait("AC", "ui-banner.gone-after-close")]
    public void Close_RemovesTheBanner()
    {
        var (_, banner) = LaunchWithBanner();
        using var process = Process.GetProcessById(banner);

        Assert.Equal(ExitCodes.Ok, UiTool.Close(Session).ExitCode);

        Assert.True(process.WaitForExit(2000), "The banner is still there 2 s after close.");
    }

    [Fact]
    [Trait("AC", "ui-banner.gone-after-crash")]
    public void AppThatDies_TakesTheBannerWithIt()
    {
        var (app, banner) = LaunchWithBanner();
        using var process = Process.GetProcessById(banner);

        using (var crashing = Process.GetProcessById(app))
        {
            crashing.Kill();
        }

        Assert.True(process.WaitForExit(2000), "The banner is still there 2 s after the app died.");
    }

    [Fact]
    [Trait("AC", "ui-banner.no-banner")]
    public void NoBanner_LaunchesTheAppAlone()
    {
        var data = Launch("--no-banner");

        Assert.True(data.TryGetProperty("banner", out var banner), $"No data.banner in {data}");
        Assert.Equal("off", banner.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, banner.GetProperty("processId").ValueKind);
        Assert.Equal(ExitCodes.Ok, UiTool.Doctor(Session).ExitCode);
        Assert.DoesNotContain(Native.VisibleWindows(), w => Native.Title(w) is Chinese or English);
    }

    [Fact]
    [Trait("AC", "ui-banner.no-banner")]
    public void Usage_NamesTheOption()
    {
        using var process = Start("ui");

        Assert.Contains("--no-banner", process.StandardError.ReadToEnd());
    }

    [Theory]
    [Trait("AC", "ui-banner.language")]
    [InlineData("""{ "version": 1, "developerLanguage": "zh-TW" }""", Chinese)]
    [InlineData("""{ "version": 1, "developerLanguage": "繁體中文" }""", Chinese)]
    [InlineData("""{ "version": 1, "developerLanguage": "en" }""", English)]
    [InlineData("""{ "version": 1 }""", English)]
    [InlineData("""{ "version": """, English)]
    public void Text_FollowsTheDeveloperLanguage(string config, string expected)
    {
        WriteConfig(config);

        Assert.Equal(expected, BannerText.ForFolder(_repo.Root));
    }

    [Fact]
    [Trait("AC", "ui-banner.failure-continues")]
    public void BannerThatCannotStart_LeavesTheLaunchSuccessfulWithAWarning() =>
        AssertLaunchWarns(app => BannerProcess.Show(Path.Combine(_folder, "missing.exe"), app, English), null);

    [Fact]
    [Trait("AC", "ui-banner.failure-continues")]
    public void BannerThatReportsAFailure_LeavesTheLaunchSuccessfulWithAWarning() =>
        AssertLaunchWarns(_ => BannerStatus.Failed("cannot be kept out of screenshots"), "cannot be kept out of screenshots");

    [Fact]
    [Trait("AC", "ui-launch.output-released")]
    public async Task Launch_ReleasesTheOutputOfItsCallerWhileTheAppRuns()
    {
        using var process = Start("ui", "launch", TestApp, "--session", Session, "--timeout", "20");

        var output = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        var released = await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(25))) == output;

        Assert.Equal(ExitCodes.Ok, UiTool.Doctor(Session).ExitCode);
        Assert.True(released, "The caller still waits for the end of the output while the app runs.");
        Assert.Contains("Launched Sforge.UiTestApp.exe", (await output)[0]);
        Assert.Contains(Native.VisibleWindows(), w => Native.Title(w) == English);
    }

    private void AssertLaunchWarns(Func<int, BannerStatus> showBanner, string? reason)
    {
        var launch = UiTool.Launch(Session, TestApp, null, null, TimeSpan.FromSeconds(20), showBanner);

        Assert.Equal(ExitCodes.Ok, launch.ExitCode);
        var data = JsonSerializer.SerializeToElement(launch.Data, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.True(data.TryGetProperty("banner", out var banner), $"No banner in {data}");
        Assert.Equal("failed", banner.GetProperty("state").GetString());
        var error = banner.GetProperty("error").GetString();
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains(reason ?? error, launch.Message);
        Assert.Equal(ExitCodes.Ok, UiTool.Click(Session, "AgreeBox").ExitCode);
    }

    private void WriteConfig(string json) => File.WriteAllText(Path.Combine(_repo.Root, ".sforge.json"), json);

    private Bitmap Screenshot(string name)
    {
        var path = Path.Combine(_folder, name);
        Assert.Equal(ExitCodes.Ok, UiTool.Screenshot(Session, path, null).ExitCode);
        return new Bitmap(path);
    }

    private (int App, int Banner) LaunchWithBanner()
    {
        var data = Launch();
        Assert.True(data.TryGetProperty("banner", out var banner), $"No data.banner in {data}");
        Assert.True(banner.GetProperty("state").GetString() == "shown", $"The banner is not shown: {banner}");
        return (data.GetProperty("processId").GetInt32(), banner.GetProperty("processId").GetInt32());
    }

    /// <summary>Launches the test app with the built sforge.exe and returns <c>data</c> of its answer.</summary>
    private JsonElement Launch(params string[] options)
    {
        using var process = Start(["ui", "launch", TestApp, "--session", Session, "--timeout", "20", .. options, "--json"]);
        var text = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            lock (text)
            {
                text.AppendLine(e.Data);
            }
        };
        process.BeginOutputReadLine();
        Assert.True(process.WaitForExit(30_000), "sforge ui launch did not finish.");

        // Does not wait for the end of the output: only ui-launch.output-released is about that.
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (text)
            {
                if (text.ToString().TrimEnd().EndsWith("\n}", StringComparison.Ordinal))
                {
                    return JsonDocument.Parse(text.ToString()).RootElement.GetProperty("data");
                }

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"No JSON answer: {text}");
            }

            Thread.Sleep(20);
        }
    }

    private Process Start(params string[] arguments) => Process.Start(new ProcessStartInfo(Sforge, arguments)
    {
        WorkingDirectory = _repo.Root,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        CreateNoWindow = true,
    })!;

    /// <summary>The one visible window of the banner process.</summary>
    private static nint BannerWindow(int banner) =>
        Assert.Single(Native.VisibleWindows(), w => Native.ProcessOf(w) == banner);

    private static class Native
    {
        // Physical pixels, whatever the DPI awareness of the test host is.
        public static int PrimaryWidth => Metric(0);

        public static int PrimaryHeight => Metric(1);

        private static int Metric(int index)
        {
            SetThreadDpiAwarenessContext(-4);
            return GetSystemMetrics(index);
        }

        public static List<nint> VisibleWindows()
        {
            SetThreadDpiAwarenessContext(-4);
            var windows = new List<nint>();
            EnumWindows((window, _) =>
            {
                if (IsWindowVisible(window))
                {
                    windows.Add(window);
                }

                return true;
            }, 0);
            return windows;
        }

        public static int ProcessOf(nint window)
        {
            GetWindowThreadProcessId(window, out var process);
            return process;
        }

        public static string Title(nint window)
        {
            var text = new char[256];
            return new string(text, 0, GetWindowTextW(window, text, text.Length));
        }

        public readonly record struct Point(int X, int Y);

        public readonly record struct Rect(int Left, int Top, int Right, int Bottom);

        private delegate bool EnumWindowsCallback(nint window, nint parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(nint window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(nint window, char[] text, int size);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint window, out int process);

        [DllImport("user32.dll")]
        private static extern nint SetThreadDpiAwarenessContext(nint context);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        public static extern nint GetWindowLongPtrW(nint window, int index);

        [DllImport("user32.dll")]
        public static extern nint WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(nint window, out Rect rect);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    }
}
