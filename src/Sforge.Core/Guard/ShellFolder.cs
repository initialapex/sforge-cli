namespace Sforge.Core.Guard;

/// <summary>
/// The folder a command of a line runs in, followed through <c>cd</c> and <c>git -C</c>. Only the text of the line is
/// read: a folder that a variable or a substitution decides is not <see cref="Known"/>.
/// </summary>
public sealed record ShellFolder(string? Path, bool Known = true)
{
    public static ShellFolder Unknown { get; } = new(null, Known: false);

    /// <summary>The folder that <c>popd</c> returns to, with its own <see cref="Pushed"/>.</summary>
    public ShellFolder? Pushed { get; init; }

    /// <summary>The folder after <paramref name="text"/>, an argument of <c>cd</c> or <c>git -C</c>, is entered from this one.</summary>
    public ShellFolder Enter(string text)
    {
        if (text.Length == 0)
        {
            return this;
        }

        if (text == "-" || text.IndexOfAny(['$', '`', '%', '*', '?']) >= 0)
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
            if (Path is null)
            {
                return Unknown;
            }

            target = System.IO.Path.Combine(Path, target);
        }

        try
        {
            return new ShellFolder(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(target)));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Unknown;
        }
    }

    /// <summary>The folder after a <c>cd</c> command with <paramref name="args"/>; a folder that does not exist is not entered.</summary>
    public ShellFolder ChangeTo(IReadOnlyList<string> args)
    {
        // Options are PowerShell's -Path and -LiteralPath, bash's --, and cmd's /d before the folder.
        var folders = args.Where((a, i) => a == "-" || !(a.StartsWith('-') || (i > 0 && TakesValue(args[i - 1])))).ToList();
        if (folders.Count > 1 && folders[0].Equals("/d", StringComparison.OrdinalIgnoreCase))
        {
            folders.RemoveAt(0);
        }

        if (folders.Count != 1)
        {
            return Unknown;
        }

        var entered = Enter(folders[0]);
        return entered.Known && !Directory.Exists(entered.Path) ? this : entered with { Pushed = Pushed };
    }

    /// <summary>True for a PowerShell option of <c>Set-Location</c> and <c>Push-Location</c> whose value is not the folder.</summary>
    private static bool TakesValue(string option) =>
        option.StartsWith('-')
        && option[1..].ToLowerInvariant() is "stackname" or "erroraction" or "ea" or "errorvariable" or "ev"
            or "warningaction" or "wa" or "warningvariable" or "wv" or "informationaction" or "infa"
            or "informationvariable" or "iv" or "outvariable" or "ov" or "outbuffer" or "ob" or "pipelinevariable" or "pv";
}
