namespace Sforge.Cli;

/// <summary>
/// Minimal argument parser: positional words, <c>--name value</c> options, and <c>--flag</c> switches.
/// A word after an option name is its value unless the option is a known switch.
/// </summary>
public sealed class Arguments
{
    private static readonly HashSet<string> Switches =
        ["json", "yes", "replace-hooks-path", "help", "staged", "head", "all", "dry-run", "new"];

    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal);

    public List<string> Positional { get; } = [];

    public static Arguments Parse(IReadOnlyList<string> args)
    {
        var result = new Arguments();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            // "sforge --version" prints the version; elsewhere --version is an option (start, release, serial).
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg == "--" || (arg == "--version" && i == 0))
            {
                result.Positional.Add(arg);
                continue;
            }

            var name = arg[2..];
            var equals = name.IndexOf('=');
            if (equals > 0)
            {
                result._options[name[..equals]] = name[(equals + 1)..];
            }
            else if (Switches.Contains(name) || i + 1 >= args.Count)
            {
                result._flags.Add(name);
            }
            else
            {
                result._options[name] = args[++i];
            }
        }

        return result;
    }

    public string? Option(string name) => _options.TryGetValue(name, out var value) ? value : null;

    /// <summary>Every value of an option that may repeat, such as <c>--label a --label b</c>, in order.</summary>
    public IReadOnlyList<string> Options(string name) => throw new NotImplementedException();

    public bool Flag(string name) => _flags.Contains(name);
}
