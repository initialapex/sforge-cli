namespace Sforge.Core.Guard;

/// <summary>
/// A folder that a command may run in. Only the text of the line is read: a folder that a variable or a substitution
/// decides is not <see cref="Known"/>, and neither is one that cannot be looked at without waiting for another machine.
/// </summary>
public sealed record ShellFolder(string? Path, bool Known = true)
{
    public static ShellFolder Unknown { get; } = new(null, Known: false);

    /// <summary>False for a folder that is not on disk; a shell does not enter it.</summary>
    public bool Exists => Path is null || Directory.Exists(Path);

    /// <summary>True for the commands that change the folder of a shell, in bash or in PowerShell.</summary>
    public static bool IsMove(string program) =>
        program is "cd" or "chdir" or "pushd" or "set-location" or "sl" or "push-location";

    /// <summary>The folder after <paramref name="text"/>, an argument of <c>cd</c> or <c>git -C</c>, is entered from this one.</summary>
    public ShellFolder Enter(string text)
    {
        if (text.Length == 0)
        {
            return this;
        }

        // pushd +1 goes back, and Windows drops a dot or a blank at the end of a name where a shell does not.
        if (text[0] == '+' || text == "-" || text.IndexOfAny(['$', '`', '%', '*', '?', '[']) >= 0
            || text.Split('/', '\\').Any(name => name is not ("" or "." or "..") && name[^1] is '.' or ' '))
        {
            return Unknown;
        }

        var target = text;
        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal))
        {
            target = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..];
        }
        else if (OperatingSystem.IsWindows() && text[0] == '/')
        {
            // Git Bash writes C:\x as /c/x; its other roots, such as /tmp, are not known here.
            if (text.Length < 2 || !char.IsAsciiLetter(text[1]) || (text.Length > 2 && text[2] != '/'))
            {
                return Unknown;
            }

            target = $"{text[1]}:/{(text.Length > 3 ? text[3..] : string.Empty)}";
        }

        if (!System.IO.Path.IsPathFullyQualified(target))
        {
            target = Path is null ? target : System.IO.Path.Combine(Path, target);
            if (!System.IO.Path.IsPathFullyQualified(target))
            {
                return Unknown;
            }
        }

        try
        {
            // A UNC or device path is never looked at: a host that does not answer holds the hook until it times out.
            var full = System.IO.Path.GetFullPath(target);
            return full.StartsWith(@"\\", StringComparison.Ordinal)
                ? Unknown
                : new ShellFolder(System.IO.Path.TrimEndingDirectorySeparator(full));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Unknown;
        }
    }

    /// <summary>False for a folder that this user may not read: a shell can refuse to enter it. This one reads the disk each time.</summary>
    public bool CanBeEntered()
    {
        try
        {
            using var entries = Path is not null && Directory.Exists(Path) ? Directory.EnumerateFileSystemEntries(Path).GetEnumerator() : null;
            entries?.MoveNext();
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>The folder that a <c>cd</c> with <paramref name="args"/> names, whether it exists or not.</summary>
    public ShellFolder ChangeTo(IReadOnlyList<string> args)
    {
        // Options are PowerShell's -Path and -LiteralPath, bash's --, and cmd's /d before the folder.
        var folders = args.Where((a, i) => a == "-" || !(a.StartsWith('-') || (i > 0 && TakesValue(args[i - 1])))).ToList();
        if (folders.Count > 1 && folders[0].Equals("/d", StringComparison.OrdinalIgnoreCase))
        {
            folders.RemoveAt(0);
        }

        return folders.Count == 1 ? Enter(folders[0]) : Unknown;
    }

    /// <summary>True for a PowerShell option of <c>Set-Location</c> and <c>Push-Location</c> whose value is not the folder.</summary>
    private static bool TakesValue(string option) =>
        option.ToLowerInvariant() is "-stackname" or "-erroraction" or "-ea";
}
