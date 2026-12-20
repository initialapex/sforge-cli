using System.Text;
using System.Text.RegularExpressions;

namespace Sforge.Core.Guard;

/// <summary>What a <see cref="CommandStep"/> is; the groups and blocks decide how long a <c>cd</c> inside them lasts.</summary>
public enum StepKind
{
    /// <summary>A simple command with its words (none when the command only assigns variables).</summary>
    Command,

    /// <summary>The start of commands that run in a shell of their own: parentheses, or a script given to a shell.</summary>
    GroupStart,
    GroupEnd,

    /// <summary>The start of commands that may be skipped: braces, or a branch or loop of bash.</summary>
    BlockStart,
    BlockEnd,
}

/// <summary>How a step hands over to the next one.</summary>
public enum StepJoin
{
    Sequence,
    And,
    Or,
    Pipe,
}

/// <summary>One step of a command line, joined to the step after it by <see cref="Join"/>.</summary>
public sealed record CommandStep(StepKind Kind, IReadOnlyList<string> Words, StepJoin Join = StepJoin.Sequence);

/// <summary>
/// Splits a shell command line (bash or PowerShell) into simple commands and their words.
/// It is a lenient tokenizer for classification, not a full shell parser: quotes are honored;
/// the separators <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c>, and line breaks end a command;
/// and redirects, comments, and the bodies of here-documents are not words.
/// </summary>
public static partial class CommandLine
{
    private static readonly string[] Shells = ["bash", "sh", "dash", "zsh", "ksh", "pwsh", "powershell", "cmd", "ssh", "wsl"];

    [GeneratedRegex("""\G(?<!<)<<(?<tabs>-?)[ \t]*(?:'(?<end>[^'\r\n]+)'|"(?<end>[^"\r\n]+)"|\\?(?<end>[^\s;&|<>()'"\\]+))""")]
    private static partial Regex HereDocument();

    [GeneratedRegex("""\G@(?<quote>['"])[ \t]*\r?\n(?:.*\n)*?\k<quote>@""")]
    private static partial Regex HereString();

    [GeneratedRegex(@"^(?:[A-Za-z]:|\.\.?)\\")]
    private static partial Regex WindowsPath();

    public static IReadOnlyList<IReadOnlyList<string>> Split(string commandLine) =>
        Steps(commandLine).Where(s => s.Words.Count > 0).Select(s => s.Words).ToList();

    /// <summary>The commands of <see cref="Split"/> with the starts and ends of groups and blocks between them.</summary>
    public static IReadOnlyList<CommandStep> Steps(string commandLine)
    {
        var steps = new List<CommandStep>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        var isRedirectTarget = false;
        char? quote = null;

        // Open groups, and open parentheses inside a word, such as those of $(...).
        var groups = 0;
        var inner = 0;
        var innerIsGroup = false;

        // Here-documents whose bodies start after this line, and the first step of this line.
        var documents = new List<(string End, bool Tabs)>();
        var lineStart = 0;

        void EndWord()
        {
            if (inWord && !isRedirectTarget)
            {
                words.Add(word.ToString());
            }

            isRedirectTarget &= !inWord;
            word.Clear();
            inWord = false;
        }

        void EndCommand(StepJoin join = StepJoin.Sequence)
        {
            EndWord();
            isRedirectTarget = false;
            AddCommand(steps, words);
            words.Clear();

            // Without words before it, the separator follows a group or a block; a line break there separates nothing.
            if (join != StepJoin.Sequence && steps.Count > 0)
            {
                steps[^1] = steps[^1] with { Join = join };
            }

            // The rest of a substitution also runs in its own shell.
            if (inner > 0 && !innerIsGroup)
            {
                innerIsGroup = true;
                steps.Add(new CommandStep(StepKind.GroupStart, []));
            }
        }

        bool At(int index, char expected) => index < commandLine.Length && commandLine[index] == expected;

        // Returns the last character of the here-document operator and its end word, or null when there is none here.
        int? ReadHereDocument(int index)
        {
            var match = HereDocument().Match(commandLine, index);
            if (!match.Success)
            {
                return null;
            }

            documents.Add((match.Groups["end"].Value, match.Groups["tabs"].Length > 0));
            return index + match.Length - 1;
        }

        // Returns the last character of the bodies that start after the line break. A body without its end word is
        // read as commands: "<<" may have been something else, and a push must not get lost in it.
        int SkipDocuments(int index, bool toShell)
        {
            foreach (var (end, tabs) in documents)
            {
                var body = new Regex($@"\G(?<text>(?:.*\n)*?){(tabs ? @"\t*" : "")}{Regex.Escape(end)}\r?(?=\n|\z)").Match(commandLine, index + 1);
                if (!body.Success)
                {
                    break;
                }

                if (toShell)
                {
                    steps.AddRange([new(StepKind.GroupStart, []), .. Steps(body.Groups["text"].Value), new(StepKind.GroupEnd, [])]);
                }

                index += body.Length;
            }

            documents.Clear();
            return index;
        }

        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (quote is not null)
            {
                if (c == quote)
                {
                    quote = null;
                }
                else if (c == '\\' && quote == '"' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\'
                         && !ClosesWindowsPath(commandLine, i + 1, word))
                {
                    word.Append(commandLine[++i]);
                }
                else if (c == '<' && quote == '"' && At(i + 1, '<') && word.ToString().Contains("$(") && ReadHereDocument(i) is { } last)
                {
                    i = last;
                }
                else if (c == '\n' && documents.Count > 0)
                {
                    i = SkipDocuments(i, toShell: false);
                }
                else
                {
                    word.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"' or '\'':
                    quote = c;
                    inWord = true;
                    break;
                case ' ' or '\t':
                    EndWord();
                    break;
                case '\n':
                    EndCommand();
                    if (documents.Count > 0)
                    {
                        i = SkipDocuments(i, steps.Skip(lineStart).SelectMany(s => s.Words).Any(w => Shells.Contains(ProgramName(w))));
                    }

                    lineStart = steps.Count;
                    break;
                case '\r' or ';':
                    EndCommand();
                    break;
                case '#' when !inWord:
                    i = EndOfLine(commandLine, i) - 1;
                    break;
                case '<' when At(i + 1, '#') && commandLine.IndexOf("#>", i, StringComparison.Ordinal) is > 0 and var end:
                    i = end + 1;
                    break;
                case '@' when !inWord && HereString().Match(commandLine, i) is { Success: true } text:
                    word.Append(text.Value);
                    inWord = true;
                    i += text.Length - 1;
                    break;
                case '&' when At(i + 1, '&'):
                    i++;
                    EndCommand(StepJoin.And);
                    break;
                case '&' when At(i + 1, '>'):
                    EndWord();
                    break;
                case '<' or '>':
                    // The number or the star directly before a redirect names the stream.
                    if (word.ToString() is var stream && (stream == "*" || stream.All(char.IsAsciiDigit)))
                    {
                        word.Clear();
                        inWord = false;
                    }

                    EndWord();
                    if (ReadHereDocument(i) is { } endWord)
                    {
                        i = endWord;
                        break;
                    }

                    while (i + 1 < commandLine.Length && commandLine[i + 1] is '<' or '>' or '&' or '|')
                    {
                        i++;
                    }

                    isRedirectTarget = true;
                    break;
                case '|' when At(i + 1, '|'):
                    i++;
                    EndCommand(StepJoin.Or);
                    break;
                case '|':
                    EndCommand(StepJoin.Pipe);
                    break;
                case '(' when !inWord:
                    EndCommand();
                    groups++;
                    steps.Add(new CommandStep(StepKind.GroupStart, []));
                    break;
                case '(':
                    inner++;
                    word.Append(c);
                    break;
                case ')' when inner == 1 && innerIsGroup:
                    inner = 0;
                    innerIsGroup = false;
                    EndCommand();
                    steps.Add(new CommandStep(StepKind.GroupEnd, []));
                    break;
                case ')' when inner > 0:
                    inner--;
                    word.Append(c);
                    inWord = true;
                    break;
                case ')' when groups > 0:
                    EndCommand();
                    groups--;
                    steps.Add(new CommandStep(StepKind.GroupEnd, []));
                    break;
                case '{' or '}' when !inWord:
                    EndCommand();
                    steps.Add(new CommandStep(c == '{' ? StepKind.BlockStart : StepKind.BlockEnd, []));
                    break;
                case ')' when !inWord:
                    EndCommand();
                    break;
                default:
                    word.Append(c);
                    inWord = true;
                    break;
            }
        }

        EndCommand();
        return steps;
    }

    private static int EndOfLine(string text, int index) =>
        text.IndexOfAny(['\r', '\n'], index) is >= 0 and var end ? end : text.Length;

    /// <summary>
    /// True when the quote at <paramref name="index"/>, after a backslash, ends a Windows path such as
    /// <c>"C:\repo\"</c>: PowerShell closes the string there, and bash text does not quote a word in a path like that.
    /// </summary>
    private static bool ClosesWindowsPath(string text, int index, StringBuilder word) =>
        text[index] == '"'
        && (index + 1 == text.Length || text[index + 1] is ' ' or '\t' or '\r' or '\n' or ';' or '&' or '|' or ')' or '}')
        && WindowsPath().IsMatch(word.ToString());

    /// <summary>
    /// Adds the command without leading shell keywords, environment assignments, and the PowerShell call operator; the
    /// keywords of branches and loops become the starts and ends of blocks.
    /// </summary>
    private static void AddCommand(List<CommandStep> steps, List<string> words)
    {
        var start = 0;
        for (; start < words.Count; start++)
        {
            switch (words[start])
            {
                case "&" or "if" or "exec" or "command":
                    continue;
                case "then" or "do":
                    steps.Add(new CommandStep(StepKind.BlockStart, []));
                    continue;
                case "else":
                    steps.Add(new CommandStep(StepKind.BlockEnd, []));
                    steps.Add(new CommandStep(StepKind.BlockStart, []));
                    continue;
                case "elif" or "fi" or "done" or "esac":
                    steps.Add(new CommandStep(StepKind.BlockEnd, []));
                    continue;
                case var w when IsAssignment(w):
                    continue;
            }

            break;
        }

        // An assignment alone still counts: the substitution in it can fail, which skips what "&&" joins to it.
        if (start < words.Count || (words.Count > 0 && IsAssignment(words[^1])))
        {
            steps.Add(new CommandStep(StepKind.Command, words.Skip(start).ToArray()));
        }

        if (start < words.Count && words[start] == "case")
        {
            steps.Add(new CommandStep(StepKind.BlockStart, []));
        }
    }

    private static bool IsAssignment(string word) => word.Contains('=') && !word.StartsWith('-') && !word.Contains('/');

    /// <summary>The program name without folder and extension, lowercased: <c>C:\x\git.exe</c> becomes <c>git</c>.</summary>
    public static string ProgramName(string word)
    {
        var name = word.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        foreach (var extension in new[] { ".exe", ".cmd", ".bat", ".ps1", ".py" })
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^extension.Length];
                break;
            }
        }

        return name.ToLowerInvariant();
    }
}
