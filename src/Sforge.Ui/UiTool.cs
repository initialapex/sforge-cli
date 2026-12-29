using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Sforge.Core;

namespace Sforge.Ui;

/// <summary>The app under test, remembered between sforge ui commands (each command is its own process).</summary>
public sealed record UiSession(int ProcessId, string Executable, DateTimeOffset Started);

/// <summary>
/// The WPF verify tool (T4-4), built on FlaUI with UI Automation 3: launch the app, check it, list its controls,
/// act on them by AutomationId, read their state, take screenshots, and close it. Controls are found by
/// AutomationId in every top-level window of the process, dialogs included; never by position.
/// </summary>
public static partial class UiTool
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2.</summary>
    private static readonly nint PerMonitorAwareV2 = -4;

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool SetProcessDpiAwarenessContext(nint value);

    // Without DPI awareness, Windows reports scaled coordinates on a scaled display, and screenshots and
    // clicks land in the wrong place. Once per process, before any UI Automation call.
    static UiTool() => SetProcessDpiAwarenessContext(PerMonitorAwareV2);

    /// <param name="showBanner">Shows the test banner for the process id of the app; null shows none.</param>
    public static Outcome Launch(string sessionFile, string executable, string? arguments, string? workingDirectory, TimeSpan timeout,
        Func<int, BannerStatus>? showBanner = null)
    {
        if (!File.Exists(executable))
        {
            return Outcome.Error($"{executable} does not exist. Build the app first.");
        }

        if (Load(sessionFile) is { } old && IsRunning(old.ProcessId))
        {
            return Outcome.Error($"An app from an earlier launch is still running (process {old.ProcessId}). Run sforge ui close first; sforge never drives an instance it did not start.");
        }

        var info = new ProcessStartInfo(executable, arguments ?? string.Empty)
        {
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(Path.GetFullPath(executable))!,
            UseShellExecute = false,
        };
        var app = Application.Launch(info);
        using var automation = new UIA3Automation();
        var window = app.GetMainWindow(automation, timeout);
        if (window is null)
        {
            app.Kill();
            return Outcome.Error($"The app showed no main window within {timeout.TotalSeconds:0} s; it was stopped.");
        }

        var session = new UiSession(app.ProcessId, Path.GetFullPath(executable), DateTimeOffset.Now);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(sessionFile))!);
        File.WriteAllText(sessionFile, JsonSerializer.Serialize(session, JsonOptions));
        var banner = showBanner?.Invoke(app.ProcessId) ?? BannerStatus.Off;
        var warning = banner.Error is null ? string.Empty : $"\nWarning: the test banner is not shown: {banner.Error}";
        return Outcome.Ok($"Launched {Path.GetFileName(executable)} (process {app.ProcessId}): \"{window.Title}\".{warning}",
            new { processId = app.ProcessId, title = window.Title, banner });
    }

    /// <summary>Is the launched app worth driving: running, responding, with a window.</summary>
    public static Outcome Doctor(string sessionFile) => WithApp(sessionFile, (app, windows, _) =>
    {
        var process = Process.GetProcessById(app.ProcessId);
        var titles = windows.Select(w => w.Title).ToList();
        return process.Responding
            ? Outcome.Ok($"Process {app.ProcessId} is running and responding. Windows: {string.Join(", ", titles.Select(t => $"\"{t}\""))}.",
                new { processId = app.ProcessId, responding = true, windows = titles })
            : Outcome.Error($"Process {app.ProcessId} is not responding.", new { processId = app.ProcessId, responding = false });
    });

    /// <summary>The control tree with control type, AutomationId, name, and state; the evidence form of the UI.</summary>
    public static Outcome Tree(string sessionFile, string? rootId, int depth) => WithApp(sessionFile, (_, windows, _) =>
    {
        var text = new StringBuilder();
        var roots = rootId is null ? windows.Cast<AutomationElement>().ToList() : [FindOrThrow(windows, rootId)];
        foreach (var root in roots)
        {
            Write(root, 0, depth, text);
        }

        return Outcome.Ok(text.ToString().TrimEnd(), new { tree = text.ToString() });
    });

    public static Outcome Click(string sessionFile, string id) => WithApp(sessionFile, (_, windows, _) =>
    {
        var element = FindOrThrow(windows, id);
        if (!element.IsEnabled)
        {
            return Outcome.Error($"'{id}' is disabled.");
        }

        // Invoke and toggle through their patterns: no mouse movement, no dependence on screen position.
        if (element.Patterns.Invoke.IsSupported)
        {
            element.Patterns.Invoke.Pattern.Invoke();
        }
        else if (element.Patterns.Toggle.IsSupported)
        {
            element.Patterns.Toggle.Pattern.Toggle();
        }
        else if (element.Patterns.SelectionItem.IsSupported)
        {
            element.Patterns.SelectionItem.Pattern.Select();
        }
        else
        {
            element.Click();
        }

        return Outcome.Ok($"Clicked '{id}'.");
    });

    public static Outcome Type(string sessionFile, string id, string text) => WithApp(sessionFile, (_, windows, _) =>
    {
        var element = FindOrThrow(windows, id);
        if (element.Patterns.Value.IsSupported && !element.Patterns.Value.Pattern.IsReadOnly)
        {
            element.Patterns.Value.Pattern.SetValue(text);
        }
        else
        {
            element.Focus();
            FlaUI.Core.Input.Keyboard.Type(text);
        }

        return Outcome.Ok($"Typed into '{id}'.");
    });

    public static Outcome Select(string sessionFile, string id, string item) => WithApp(sessionFile, (_, windows, _) =>
    {
        var element = FindOrThrow(windows, id);
        switch (element.ControlType)
        {
            case ControlType.ComboBox:
                element.AsComboBox().Select(item);
                break;
            case ControlType.List:
                element.AsListBox().Select(item);
                break;
            case ControlType.Tab:
                element.AsTab().SelectTabItem(item);
                break;
            default:
                return Outcome.Error($"'{id}' is a {element.ControlType}; select works on combo boxes, lists, and tabs.");
        }

        return Outcome.Ok($"Selected '{item}' in '{id}'.");
    });

    /// <summary>The observable state of a control: its value, text, check state, or selection.</summary>
    public static Outcome Read(string sessionFile, string id) => WithApp(sessionFile, (_, windows, _) =>
    {
        var value = ReadValue(FindOrThrow(windows, id));
        return Outcome.Ok(value, new { id, value });
    });

    /// <summary>Waits until a control's state matches a pattern: UI updates are asynchronous.</summary>
    public static Outcome Wait(string sessionFile, string id, string pattern, TimeSpan timeout) => WithApp(sessionFile, (_, windows, _) =>
    {
        var regex = new Regex(pattern);
        var watch = Stopwatch.StartNew();
        var last = string.Empty;
        while (watch.Elapsed < timeout)
        {
            var element = Find(windows, id);
            if (element is not null)
            {
                last = ReadValue(element);
                if (regex.IsMatch(last))
                {
                    return Outcome.Ok($"'{id}' is \"{last}\" after {watch.ElapsedMilliseconds} ms.", new { id, value = last });
                }
            }

            Thread.Sleep(100);
        }

        return Outcome.Error($"'{id}' did not match '{pattern}' within {timeout.TotalSeconds:0.#} s; last value: \"{last}\".", new { id, value = last });
    });

    public static Outcome Screenshot(string sessionFile, string path, string? id) => WithApp(sessionFile, (_, windows, _) =>
    {
        // The whole main window by default: the app's title bar shows which app is under test.
        AutomationElement target = id is null ? windows[0] : FindOrThrow(windows, id);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        FlaUI.Core.Capturing.Capture.Element(target).ToFile(path);
        return Outcome.Ok($"Saved a screenshot of {(id is null ? $"\"{windows[0].Title}\"" : $"'{id}'")} to {path}.", new { path });
    });

    public static Outcome Close(string sessionFile)
    {
        var session = Load(sessionFile);
        if (session is null)
        {
            return Outcome.Ok("No app was launched.");
        }

        if (IsRunning(session.ProcessId))
        {
            using var process = Process.GetProcessById(session.ProcessId);
            Application.Attach(session.ProcessId).Close();
            if (!process.WaitForExit(5000))
            {
                // Only the process this tool started is ever stopped.
                process.Kill(entireProcessTree: true);
            }
        }

        File.Delete(sessionFile);
        return Outcome.Ok($"Closed process {session.ProcessId}.");
    }

    private static Outcome WithApp(string sessionFile, Func<Application, Window[], UIA3Automation, Outcome> action)
    {
        var session = Load(sessionFile);
        if (session is null || !IsRunning(session.ProcessId))
        {
            return Outcome.Error("No running app from sforge ui launch. Launch it first.");
        }

        var app = Application.Attach(session.ProcessId);
        using var automation = new UIA3Automation();
        var windows = app.GetAllTopLevelWindows(automation);
        if (windows.Length == 0)
        {
            return Outcome.Error($"Process {session.ProcessId} has no window.");
        }

        try
        {
            return action(app, windows, automation);
        }
        catch (ElementNotFoundException ex)
        {
            return Outcome.Error(ex.Message);
        }
    }

    private static AutomationElement? Find(Window[] windows, string id) =>
        windows.Select(w => w.FindFirstDescendant(cf => cf.ByAutomationId(id))).FirstOrDefault(e => e is not null);

    private static AutomationElement FindOrThrow(Window[] windows, string id) =>
        Find(windows, id) ?? throw new ElementNotFoundException(
            $"No control with AutomationId '{id}'. Run sforge ui tree to see the ids; add AutomationProperties.AutomationId in the XAML if it is missing.");

    private static string ReadValue(AutomationElement element)
    {
        if (element.Patterns.Toggle.IsSupported)
        {
            return element.Patterns.Toggle.Pattern.ToggleState.Value.ToString();
        }

        if (element.ControlType == ControlType.ComboBox)
        {
            return element.AsComboBox().SelectedItem?.Text ?? element.Patterns.Value.PatternOrDefault?.Value.ValueOrDefault ?? string.Empty;
        }

        if (element.Patterns.Value.IsSupported)
        {
            return element.Patterns.Value.Pattern.Value.ValueOrDefault ?? string.Empty;
        }

        if (element.Patterns.Selection.IsSupported)
        {
            return string.Join(", ", element.Patterns.Selection.Pattern.Selection.ValueOrDefault?.Select(s => s.Name) ?? []);
        }

        return element.Name;
    }

    private static void Write(AutomationElement element, int level, int depth, StringBuilder text)
    {
        var id = element.Properties.AutomationId.ValueOrDefault;
        var state = element.IsEnabled ? string.Empty : " [disabled]";
        text.Append(new string(' ', level * 2))
            .Append(element.ControlType)
            .Append(string.IsNullOrEmpty(id) ? string.Empty : $" #{id}")
            .Append(string.IsNullOrEmpty(element.Name) ? string.Empty : $" \"{element.Name}\"")
            .Append(state)
            .Append('\n');
        if (level >= depth)
        {
            return;
        }

        foreach (var child in element.FindAllChildren())
        {
            Write(child, level + 1, depth, text);
        }
    }

    private static UiSession? Load(string sessionFile) =>
        File.Exists(sessionFile) ? JsonSerializer.Deserialize<UiSession>(File.ReadAllText(sessionFile)) : null;

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class ElementNotFoundException(string message) : Exception(message);
}
