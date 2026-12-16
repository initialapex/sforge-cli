namespace Sforge.Core.Tasks;

/// <summary>
/// The task types of <c>/sforge:forge</c>, one playbook each (T3-g). A study analyzes or reviews code and ends in a
/// report instead of a merge.
/// </summary>
public enum TaskType
{
    Feat,
    Fix,
    Refactor,
    Perf,
    Docs,
    Hotfix,
    Chore,
    Study,
}

public static class TaskTypes
{
    public static IReadOnlyList<TaskType> All { get; } = Enum.GetValues<TaskType>();

    public static string ToKey(this TaskType type) => type.ToString().ToLowerInvariant();

    public static bool TryParse(string? text, out TaskType type)
    {
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.ToKey(), text, StringComparison.OrdinalIgnoreCase))
            {
                type = candidate;
                return true;
            }
        }

        type = default;
        return false;
    }

    public static string Keys => string.Join(", ", All.Select(t => t.ToKey()));
}
