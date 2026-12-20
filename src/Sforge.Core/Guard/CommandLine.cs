using System.Text;

namespace Sforge.Core.Guard;

/// <summary>
/// Splits a shell command line (bash or PowerShell) into simple commands and their words.
/// It is a lenient tokenizer for classification, not a full shell parser: quotes are honored,
/// and the separators <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c>, and line breaks end a command.
/// </summary>
public static class CommandLine
{
    public static IReadOnlyList<IReadOnlyList<string>> Split(string commandLine) =>
        Words(commandLine).Select(Normalize).Where(c => c.Count > 0).ToList();

    /// <summary>The commands with every word they were written with, such as a leading assignment.</summary>
    internal static List<IReadOnlyList<string>> Words(string commandLine)
    {
        var commands = new List<IReadOnlyList<string>>();
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;
        char? quote = null;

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
                commands.Add(words.ToArray());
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
                case '(' or ')' or '{' or '}' when !inWord:
                    // Grouping and PowerShell script blocks: treat as separators.
                    EndCommand();
                    break;
                default:
                    word.Append(c);
                    inWord = true;
                    break;
            }
        }

        EndCommand();
        return commands;
    }

    /// <summary>Drops leading environment assignments and the PowerShell call operator.</summary>
    internal static IReadOnlyList<string> Normalize(IReadOnlyList<string> words)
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
