using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Sforge.Core;

namespace Sforge.Ui;

/// <summary>
/// The process that shows the banner: the hidden command <c>sforge ui banner</c>, started by <see cref="BannerProcess"/>.
/// It watches the app under test itself, so a normal close and a crash both take the banner away.
/// </summary>
public static partial class BannerWindow
{
    /// <summary>The answer on standard output once the banner is on the screen; any other line is the reason why it is not.</summary>
    internal const string ShownAnswer = "shown";

    /// <summary>Shows the banner until the app ends.</summary>
    public static int Run(int appProcessId, string text, TextWriter stdout)
    {
        try
        {
            // The open handle keeps the process id from being reused for another process.
            using var app = Process.GetProcessById(appProcessId);
            var appHandle = app.SafeHandle;
            if (app.HasExited)
            {
                throw new InvalidOperationException("The app has already ended.");
            }

            Show(text);
            stdout.WriteLine(ShownAnswer);
            stdout.Flush();
            PumpUntilExit(appHandle);
            return ExitCodes.Ok;
        }
        catch (Exception ex)
        {
            // Returning ends the process, and the window with it.
            stdout.WriteLine(ex.Message.ReplaceLineEndings(" "));
            return ExitCodes.Error;
        }
    }

    private static void Show(string text)
    {
        // Older versions of Windows accept the exclusion but capture the window as a black area.
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException("This version of Windows cannot keep the banner out of screenshots (Windows 10 version 2004 or later can).");
        }

        // Physical pixels: otherwise Windows scales the window, and it misses the edges of the monitor.
        SetThreadDpiAwarenessContext(PerMonitorAwareV2);
        int width = GetSystemMetrics(PrimaryWidth), height = GetSystemMetrics(PrimaryHeight);
        var window = CreateWindowExW(Layered | ClickThrough | Topmost | ToolWindow | NoActivate,
            "Static", text, Popup, 0, 0, width, height, 0, 0, 0, 0);
        Check(window != 0, "create the banner window");

        // Before the window is visible, so that no screenshot can catch it.
        Check(SetWindowDisplayAffinity(window, ExcludeFromCapture), "keep the banner out of screenshots");

        using (var image = BannerImage.Paint(width, height, GetDpiForWindow(window) / 96f, text))
        {
            SetImage(window, image);
        }

        ShowWindow(window, ShowWithoutActivating);
    }

    private static void SetImage(nint window, Bitmap image)
    {
        var context = CreateCompatibleDC(0);
        var bitmap = image.GetHbitmap(Color.FromArgb(0));
        var previous = SelectObject(context, bitmap);
        try
        {
            var size = new Size(image.Width, image.Height);
            var origin = new Point(0, 0);
            var blend = new Blend { ConstantAlpha = 255, Format = PerPixelAlpha };
            Check(UpdateLayeredWindow(window, 0, origin, size, context, origin, 0, blend, UseBlend), "draw the banner");
        }
        finally
        {
            SelectObject(context, previous);
            DeleteObject(bitmap);
            DeleteDC(context);
        }
    }

    /// <summary>Handles window messages, without which Windows calls the window hung, until the process ends.</summary>
    private static void PumpUntilExit(SafeHandle process)
    {
        nint[] handles = [process.DangerousGetHandle()];
        while (true)
        {
            var signal = MsgWaitForMultipleObjects(1, handles, false, uint.MaxValue, AllInput);
            Check(signal != WaitFailed, "wait for the end of the app");
            if (signal == 0)
            {
                return;
            }

            while (PeekMessageW(out var message, 0, 0, 0, RemoveMessage))
            {
                DispatchMessageW(message);
            }
        }
    }

    private static void Check(bool succeeded, string action)
    {
        if (!succeeded)
        {
            throw new Win32Exception($"Cannot {action}: {Marshal.GetLastPInvokeErrorMessage()}");
        }
    }

    private const nint PerMonitorAwareV2 = -4;
    private const int PrimaryWidth = 0, PrimaryHeight = 1;
    private const uint Layered = 0x80000, ClickThrough = 0x20, Topmost = 0x8, ToolWindow = 0x80, NoActivate = 0x08000000;
    private const uint Popup = 0x80000000;
    private const uint ExcludeFromCapture = 0x11;
    private const int ShowWithoutActivating = 8;
    private const byte PerPixelAlpha = 1;
    private const uint UseBlend = 2;
    private const uint AllInput = 0x04FF, WaitFailed = 0xFFFFFFFF, RemoveMessage = 1;

    private readonly record struct Point(int X, int Y);

    private readonly record struct Size(int Width, int Height);

    private struct Blend
    {
        public byte Operation, Flags, ConstantAlpha, Format;
    }

    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam, LParam;
        public uint Time;
        public Point Cursor;
        public uint Private;
    }

    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(nint window, uint affinity);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateLayeredWindow(nint window, nint screen, in Point position, in Size size,
        nint source, in Point sourcePosition, uint colorKey, in Blend blend, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int command);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint MsgWaitForMultipleObjects(uint count, nint[] handles,
        [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds, uint wakeMask);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(in Message message);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint context);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint context, nint item);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint item);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint context);
}
