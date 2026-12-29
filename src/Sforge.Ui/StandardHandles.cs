using System.Runtime.InteropServices;

namespace Sforge.Ui;

/// <summary>The standard input, output, and error of this process.</summary>
public static partial class StandardHandles
{
    private const uint Inherit = 0x1;

    /// <summary>
    /// Keeps the standard handles from every process started later. A caller that captures the output of sforge
    /// reads until the last copy of the pipe closes, so an app that inherits it would block the caller until it exits.
    /// </summary>
    public static void KeepFromChildren()
    {
        // STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE. Failing is harmless: a missing handle is not inherited.
        foreach (var id in (ReadOnlySpan<int>)[-10, -11, -12])
        {
            SetHandleInformation(GetStdHandle(id), Inherit, 0);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int id);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);
}
