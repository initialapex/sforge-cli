using System.Globalization;
using System.Text.RegularExpressions;

namespace Sforge.Core.Tasks;

/// <summary>
/// Identity of a task (workshop): the creation date plus a short name, for example
/// <c>20261206-device-refresh</c> (W-06). The branch carries only the name (W-11);
/// the worktree folder, commit trailers, and PRs carry the full id.
/// </summary>
public sealed partial record TaskId(DateOnly Date, string Name)
{
    public const string DateFormat = "yyyyMMdd";

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^(\d{8})-([a-z0-9]+(?:-[a-z0-9]+)*)$")]
    private static partial Regex IdPattern();

    public const int MaxNameLength = 48;

    /// <summary>The full id, for example <c>20261206-device-refresh</c>.</summary>
    public string Value => $"{Date.ToString(DateFormat, CultureInfo.InvariantCulture)}-{Name}";

    public override string ToString() => Value;

    /// <summary>Checks a short name: lowercase letters, digits, and single hyphens.</summary>
    public static string? ValidateName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "The name is empty.";
        }

        if (name.Length > MaxNameLength)
        {
            return $"The name is longer than {MaxNameLength} characters.";
        }

        return NamePattern().IsMatch(name)
            ? null
            : "Use lowercase letters, digits, and single hyphens, for example device-refresh.";
    }

    public static TaskId Create(DateOnly date, string name)
    {
        var error = ValidateName(name);
        if (error is not null)
        {
            throw new ArgumentException(error, nameof(name));
        }

        return new TaskId(date, name);
    }

    public static bool TryParse(string? text, out TaskId? id)
    {
        id = null;
        if (text is null)
        {
            return false;
        }

        var match = IdPattern().Match(text);
        if (!match.Success
            || !DateOnly.TryParseExact(match.Groups[1].Value, DateFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            return false;
        }

        id = new TaskId(date, match.Groups[2].Value);
        return true;
    }
}
