using System.Text.RegularExpressions;

namespace Sforge.Core.Guard;

/// <summary>The shell that runs a command line.</summary>
public enum ShellKind
{
    /// <summary>Not told, as in <c>sforge guard</c>.</summary>
    Unknown,
    Bash,
    PowerShell,
}

/// <summary>One <c>git push</c>: the words after it, and every folder it may act in.</summary>
public sealed record GuardedPush(IReadOnlyList<string> Args, IReadOnlyList<ShellFolder> Folders);

/// <summary>
/// Follows the folder through a line that bash and PowerShell read in one way. It does not parse a shell: it accepts a
/// short list of forms and gives up on all others, because a construct that is read wrong lets a push run unasked.
/// <code>
/// line     = command { ( ";" | newline | "&amp;&amp;" | "||" | "|" ) command }
/// command  = { word | redirect }, with blanks between them
/// word     = letters, digits and _ . / : + = * - ~ ^ @ (PowerShell: \ too)  |  'text'  |  "text without $, ` and escapes"
///            |  "$(cat &lt;&lt;'WORD' ... WORD)"
/// redirect = 2>&amp;1  |  [1|2|&amp;]> word  |  [1|2|&amp;]>> word  |  2>$null
/// </code>
/// </summary>
internal static partial class PlainLine
{
    // "escape" marks a backslash that is a plain character only in PowerShell.
    private const string Bare = @"(?:[\p{L}\p{Nd}_./:+=*-]|(?<escape>\\))(?:[\p{L}\p{Nd}_./:+=*~^@-]|(?<escape>\\))*";
    private const string InDouble = @"(?!~)(?>(?:[^""\\$`]+|\\(?![\\""$`\n]))*)(?<escape>\\)?";
    private const string InSingle = "(?!~)[^']*";

    // Bash 5.3 ends the here-document of a $(...) also at "EOF)", so no line of the text may start with the end word.
    [GeneratedRegex(
        @"\G(?:[ \t]+|(?<join>&&|\|\|?|[;\n])[ \t\n]*|(?<![^ \t\n;|&])(?:"
        + @"(?<redirect>[12]?>&[12]|[12&]?>>?[ \t]*(?:\$null|" + Bare + @"|""" + InDouble + @"""|'" + InSingle + "'))"
        + @"|(?<opaque>""\$\(cat <<'(?<end>\w+)'\n(?>(?:(?!\k<end>)[^\n]*\n)*)\k<end>\n[ \t]*\)"")"
        + "|(?<word>" + Bare + @")|""(?<word>" + InDouble + @")""|'(?<word>" + InSingle + ")'"
        + @")(?![^ \t\n;|&]))")]
    private static partial Regex Token();

    /// <summary>The quotes that only PowerShell takes as quotes.</summary>
    private const string PowerShellQuotes = "\u2018\u2019\u201A\u201B\u201C\u201D\u201E";

    /// <summary>Programs that neither move the shell nor touch folders or branches.</summary>
    private static readonly HashSet<string> Harmless = new(StringComparer.OrdinalIgnoreCase)
    {
        "echo", "ls", "cat", "head", "tail", "grep", "wc", "sleep", "test", "true", "false", "exit",
        "out-null", "write-output", "write-host", "select-object", "select-string", "get-content", "get-childitem", "test-path",
    };

    /// <summary>Git commands that neither switch the branch nor create or delete a worktree.</summary>
    private static readonly HashSet<string> HarmlessGit =
    [
        "add", "commit", "pull", "fetch", "merge", "status", "diff", "log", "show", "remote", "rev-parse", "tag",
    ];

    private sealed record Command(string Join, List<string> Words, List<string> Redirects);

    /// <summary>The pushes of a plain line that starts in <paramref name="start"/>, or null when the line is not plain.</summary>
    public static IReadOnlyList<GuardedPush>? Pushes(string line, ShellFolder start, ShellKind shell)
    {
        if (Read(line, shell) is not { } commands)
        {
            return null;
        }

        var pushes = new List<GuardedPush>();
        var closed = new Dictionary<ShellFolder, bool>();

        // Where the current command runs, every folder of its and-or list, and where the shell is after that list.
        IReadOnlyList<ShellFolder> here = [start], seen = [start], after = [start];
        var foldersStay = true;

        // In "a || cd x && b" the cd can be skipped and b still runs.
        var afterOr = false;

        // What runs after the last push cannot change where that push ran.
        var last = commands.FindLastIndex(c => IsPush(c.Words));
        for (var i = 0; i <= last; i++)
        {
            var (join, words, redirects) = commands[i];
            var startsList = join is ";" or "\n";
            if (startsList)
            {
                here = seen = after;
                afterOr = false;
            }
            else if (join == "||")
            {
                here = seen;
                afterOr = true;
            }

            var program = words[0].ToLowerInvariant();
            var args = words.Skip(1).ToList();
            if (IsPush(words))
            {
                // The rules also see a push behind a keyword, an assignment, or an interpreter.
                if (words[0] != "git")
                {
                    return null;
                }

                var rest = args.Skip(GuardRules.ReadGitGlobalOptions(args, start).Index + 1).ToList();
                pushes.Add(new(rest, [.. here.SelectMany(f => TargetsOf(args, f, start)).Distinct()]));
            }
            else if (ShellFolder.IsMove(program))
            {
                // An option can keep the shell where it is, as pushd -n does. /c/x is C:\x in Git Bash and C:\c\x in PowerShell.
                if (!NamesOnlyAFolder(args, shell) || (shell != ShellKind.Bash && args.Any(a => a.StartsWith('/'))))
                {
                    return null;
                }

                IReadOnlyList<ShellFolder> moved = [.. here.SelectMany(f => Moved(f, args, closed)).Distinct()];
                var piped = join == "|" || (i + 1 < commands.Count && commands[i + 1].Join == "|");
                if (piped || afterOr || (shell == ShellKind.Bash && words[0] is not ("cd" or "pushd")))
                {
                    // In bash a part of a pipe moves only itself, and the names of PowerShell move nothing.
                    (here, after) = ([.. here.Union(moved)], [.. after.Union(moved)]);
                }
                else
                {
                    var certain = startsList && foldersStay && redirects.All(r => CannotFail(r, shell));
                    (here, after) = (moved, certain ? moved : [.. after.Union(moved)]);
                }

                seen = [.. seen.Union(moved)];
                if (seen.Count > GuardRules.MaxFolders || after.Count > GuardRules.MaxFolders)
                {
                    return null;
                }
            }
            else if (program is "dotnet" or "npm")
            {
                // A build does not move the shell, but it can delete a folder that a later cd then does not enter.
                foldersStay = false;
            }
            else if (!(Harmless.Contains(program) || (words[0] == "git" && HarmlessGit.Contains(Subcommand(args)))))
            {
                return null;
            }
        }

        return pushes;
    }

    /// <summary>The folder after a <c>cd</c>. A shell does not enter one that this user may not read, and stays; which rights count differs.</summary>
    private static IEnumerable<ShellFolder> Moved(ShellFolder from, IReadOnlyList<string> args, Dictionary<ShellFolder, bool> closed)
    {
        if (from.ChangeTo(args) is not { Exists: true } to)
        {
            return [from];
        }

        if (!closed.TryGetValue(to, out var isClosed))
        {
            closed[to] = isClosed = !to.CanBeRead();
        }

        return isClosed ? [from, ShellFolder.Unknown] : [to];
    }

    /// <summary>The commands of the line, or null when a part of it is not on the list of forms.</summary>
    private static List<Command>? Read(string line, ShellKind shell)
    {
        if (shell != ShellKind.Bash && line.AsSpan().IndexOfAny(PowerShellQuotes) >= 0)
        {
            return null;
        }

        line = line.Trim(' ', '\t', '\n');
        var commands = new List<Command> { new(";", [], []) };
        var read = 0;
        for (var token = Token().Match(line); token.Success; token = token.NextMatch())
        {
            read += token.Length;
            var (_, words, redirects) = commands[^1];

            // In PowerShell 7 a "&" at the end of a command can send it to the background.
            if ((shell != ShellKind.PowerShell && token.Groups["escape"].Success)
                || (shell != ShellKind.Bash && token.Groups["redirect"].ValueSpan.StartsWith("&")))
            {
                return null;
            }

            if (token.Groups["word"] is { Success: true } word)
            {
                words.Add(word.Value);
            }
            else if (token.Groups["opaque"].Success)
            {
                words.Add("$(cat)");
            }
            else if (token.Groups["redirect"] is { Success: true } redirect)
            {
                redirects.Add(redirect.Value);
            }
            else if (token.Groups["join"] is { Success: true } join)
            {
                if (words.Count == 0)
                {
                    return null;
                }

                commands.Add(new(join.Value, [], []));
            }
        }

        if (read < line.Length || (commands[^1].Words.Count == 0 && commands[^1].Redirects.Count > 0))
        {
            return null;
        }

        commands.RemoveAll(c => c.Words.Count == 0);
        return commands;
    }

    /// <summary>True when the rules see a push in these words.</summary>
    private static bool IsPush(IReadOnlyList<string> words)
    {
        var command = CommandLine.Normalize(words);
        command = command.Count > 0 ? GuardRules.UnwrapInterpreter(command) : command;
        return command.Count > 0 && CommandLine.ProgramName(command[0]) == "git" && Subcommand([.. command.Skip(1)]) == "push";
    }

    private static string Subcommand(IReadOnlyList<string> gitArgs) =>
        gitArgs.ElementAtOrDefault(GuardRules.ReadGitGlobalOptions(gitArgs, ShellFolder.Unknown).Index) ?? string.Empty;

    /// <summary>The folder git acts in; for one that is not on disk, the session's counts and the repository is not known.</summary>
    private static IEnumerable<ShellFolder> TargetsOf(IReadOnlyList<string> gitArgs, ShellFolder folder, ShellFolder session) =>
        GuardRules.ReadGitGlobalOptions(gitArgs, folder).Folder is { Exists: true } target ? [target] : [session, ShellFolder.Unknown];

    /// <summary>True for a folder alone, so that a <c>cd</c> to an existing one cannot fail because of its arguments.</summary>
    private static bool NamesOnlyAFolder(List<string> args, ShellKind shell) =>
        args.Count == 1
            ? !args[0].StartsWith('-')
            : shell != ShellKind.Bash && args.Count == 2 && args[0].ToLowerInvariant() is "-path" or "-literalpath";

    /// <summary>A shell does not run a command whose redirect it cannot open.</summary>
    private static bool CannotFail(string redirect, ShellKind shell) =>
        redirect == "2>&1" || redirect.TrimStart('1', '2', '&', '>', ' ', '\t') == (shell == ShellKind.Bash ? "/dev/null" : "$null");
}
