using System.Text;

namespace Sforge.Core.Guard;

/// <summary>
/// One step of a command line: a simple command with its words, or, without words, the start (<see cref="Opens"/>) or
/// the end of a group in parentheses, which bash runs in a shell of its own.
/// </summary>
public sealed record CommandStep(IReadOnlyList<string> Words, bool Opens = false);

/// <summary>
/// Splits a shell command line (bash or PowerShell) into simple commands and their words.
/// It is a lenient tokenizer for classification, not a full shell parser: quotes are honored,
/// and the separators <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c>, and line breaks end a command.
/// </summary>
public static class CommandLine
{
    public static IReadOnlyList<IReadOnlyList<string>> Split(string commandLine) =>
        Steps(commandLine).Where(s => s.Words.Count > 0).Select(s => s.Words).ToList();

    /// <summary>The commands of <see cref="Split"/> with the starts and ends of the groups in parentheses between them.</summary>
    public static IReadOnlyList<CommandStep> Steps(string commandLine)
    {
        var steps = new List<CommandStep>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        char? quote = null;

        // Open groups, and open parentheses inside a word, such as those of $(...).
        var groups = 0;
        var inner = 0;

        void EndWord()
        {
            if (inWord)
            {
                words.Add(word.ToString());
                word.Clear();
                inWord = false;
            }
        }

        void EndCommand()
        {
            EndWord();
            if (words.Count > 0)
            {
                var command = Normalize(words);
                if (command.Count > 0)
                {
                    steps.Add(new CommandStep(command));
                }

                words.Clear();
            }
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
                else if (c == '\\' && quote == '"' && i + 1 < commandLine.Length && commandLine[i + 1] is '"' or '\\')
                {
                    word.Append(commandLine[++i]);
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
                case '\r' or '\n' or ';':
                    EndCommand();
                    break;
                case '&' when i + 1 < commandLine.Length && commandLine[i + 1] == '&':
                    i++;
                    EndCommand();
                    break;
                case '|':
                    if (i + 1 < commandLine.Length && commandLine[i + 1] == '|')
                    {
                        i++;
                    }

                    EndCommand();
                    break;
                case '(' when !inWord:
                    EndCommand();
                    groups++;
                    steps.Add(new CommandStep([], Opens: true));
                    break;
                case ')' when inner == 0 && groups > 0:
                    EndCommand();
                    groups--;
                    steps.Add(new CommandStep([]));
                    break;
                case ')' or '{' or '}' when !inWord:
                    // PowerShell script blocks: treat as separators.
                    EndCommand();
                    break;
                case '(' or ')':
                    inner = c == '(' ? inner + 1 : Math.Max(0, inner - 1);
                    word.Append(c);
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

    /// <summary>Drops leading environment assignments and the PowerShell call operator.</summary>
    private static IReadOnlyList<string> Normalize(IReadOnlyList<string> words)
    {
        var start = 0;
        while (start < words.Count
               && (words[start] == "&"
                   || words[start] is "if" or "then" or "do" or "else" or "elif" or "exec" or "command"
                   || (words[start].Contains('=') && !words[start].StartsWith('-') && !words[start].Contains('/'))))
        {
            start++;
        }

        return words.Skip(start).ToArray();
    }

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
