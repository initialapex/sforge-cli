using Sforge.Core.Config;
using Sforge.Core.Repo;

namespace Sforge.Core.Meeting;

/// <summary>What a role may change in the worktree (role-access).</summary>
public enum RoleAccess
{
    /// <summary>Nothing: the role only reads and talks.</summary>
    Read,

    /// <summary>Only files under <c>.sforge/scratch/</c>, such as mockups.</summary>
    Scratch,

    /// <summary>Any file.</summary>
    Code,
}

/// <summary>A role after the built-in roles and the project's definitions are merged.</summary>
public sealed record RoleDefinition(string Name, string Agent, RoleAccess Access, string? Model, IReadOnlyList<string> Phases)
{
    public string AccessKey => Access.ToString().ToLowerInvariant();
}

/// <summary>One entry of <c>roles.definitions</c> in <c>.sforge.json</c>; every field is optional.</summary>
public sealed class RoleDefinitionSettings
{
    public string? Agent { get; set; }

    public string? Access { get; set; }

    public string? Model { get; set; }

    public List<string>? Phases { get; set; }
}

/// <summary>The <c>roles</c> object of <c>.sforge.json</c> (roles-config).</summary>
public sealed class RolesSettings
{
    /// <summary>Roles the lead may invite without asking; absent: the roles of the current phase.</summary>
    public List<string>? InviteWithoutAsking { get; set; }

    public Dictionary<string, RoleDefinitionSettings>? Definitions { get; set; }
}

/// <summary>The built-in roles merged with the project's definitions.</summary>
public static class RoleCatalog
{
    /// <summary>Participant names that no role may take.</summary>
    public static readonly IReadOnlyList<string> Reserved = [Participants.Lead, Participants.Developer];

    public static IReadOnlyList<RoleDefinition> BuiltIn { get; } =
    [
        new("implementer", "sforge:implementer", RoleAccess.Code, null, ["spec", "implement"]),
        new("verifier", "sforge:verifier", RoleAccess.Read, null, ["verify"]),
        new("ui-ux", "sforge:ui-ux", RoleAccess.Scratch, null, ["spec"]),
        new("art-design", "sforge:art-design", RoleAccess.Read, null, ["spec"]),
        new("software-architect-designer", "sforge:software-architect-designer", RoleAccess.Read, null, ["spec"]),
        new("normal-user", "sforge:normal-user", RoleAccess.Read, null, ["spec"]),
        new("pro-user", "sforge:pro-user", RoleAccess.Read, null, ["spec"]),
    ];

    /// <summary>The roles in effect, or the problems of the settings (each names the role and the field).</summary>
    public static (IReadOnlyList<RoleDefinition> Roles, IReadOnlyList<string> Problems) Resolve(SforgeConfig config)
    {
        var roles = BuiltIn.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var order = BuiltIn.Select(r => r.Name).ToList();
        var problems = new List<string>();
        var definitions = config.Roles?.Definitions ?? [];
        foreach (var (name, settings) in definitions.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            if (Reserved.Contains(name))
            {
                problems.Add($"roles.definitions.{name}: '{name}' is reserved for a participant and cannot be a role.");
                continue;
            }

            var access = RoleAccess.Read;
            if (settings.Access is not null && !Enum.TryParse(settings.Access, ignoreCase: true, out access))
            {
                problems.Add($"roles.definitions.{name}.access: '{settings.Access}' is not read, scratch, or code.");
                continue;
            }

            if (roles.TryGetValue(name, out var builtIn))
            {
                roles[name] = new RoleDefinition(
                    name,
                    settings.Agent ?? builtIn.Agent,
                    settings.Access is null ? builtIn.Access : access,
                    settings.Model ?? builtIn.Model,
                    settings.Phases ?? builtIn.Phases);
                continue;
            }

            if (string.IsNullOrWhiteSpace(settings.Agent))
            {
                problems.Add($"roles.definitions.{name}.agent: a project role needs the agent it runs as (.claude/agents/<name>.md).");
                continue;
            }

            roles[name] = new RoleDefinition(name, settings.Agent, access, settings.Model, settings.Phases ?? []);
            order.Add(name);
        }

        return (order.Select(n => roles[n]).ToList(), problems);
    }

    /// <summary>The roles where a command runs, or an error outcome.</summary>
    internal static (IReadOnlyList<RoleDefinition>? Roles, Outcome? Error) Load(SforgeConfig config)
    {
        var (roles, problems) = Resolve(config);
        return problems.Count > 0
            ? (null, Outcome.Error("The roles in .sforge.json have problems:\n  " + string.Join("\n  ", problems), new { problems }))
            : (roles, null);
    }
}

/// <summary><c>sforge role list</c>.</summary>
public static class RoleCommands
{
    public static Outcome List(string cwd)
    {
        var location = RepoLocation.Find(cwd);
        if (location is null)
        {
            return Outcome.Error($"{cwd} is not inside a git repository.");
        }

        var (roles, error) = RoleCatalog.Load(SforgeConfig.Locate(location));
        if (error is not null)
        {
            return error;
        }

        var rows = roles!.Select(r => new[]
        {
            r.Name, r.Agent, r.AccessKey, r.Model ?? "(default)", r.Phases.Count == 0 ? "-" : string.Join(",", r.Phases),
        }).ToList();
        var widths = Enumerable.Range(0, rows[0].Length).Select(column => rows.Max(row => row[column].Length)).ToList();
        var lines = rows.Select(row => string.Join(" ", row.Select((cell, column) => cell.PadRight(widths[column]))).TrimEnd());
        return Outcome.Ok(string.Join("\n", lines), new
        {
            roles = roles!.Select(r => new { name = r.Name, agent = r.Agent, access = r.AccessKey, model = r.Model, phases = r.Phases }),
        });
    }
}
