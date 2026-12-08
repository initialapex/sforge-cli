using Sforge.Core.Config;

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
public sealed record RoleDefinition(string Name, string Agent, RoleAccess Access, string? Model, IReadOnlyList<string> Phases);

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
        new("implementer", "sforge:implementer", RoleAccess.Code, null, ["implement"]),
        new("verifier", "sforge:verifier", RoleAccess.Read, null, ["verify"]),
        new("ui-ux", "sforge:ui-ux", RoleAccess.Scratch, null, ["spec"]),
    ];

    /// <summary>The roles in effect, or the problems of the settings (each names the role and the field).</summary>
    public static (IReadOnlyList<RoleDefinition> Roles, IReadOnlyList<string> Problems) Resolve(SforgeConfig config) =>
        throw new NotImplementedException();
}

/// <summary><c>sforge role list</c>.</summary>
public static class RoleCommands
{
    public static Outcome List(string cwd) => throw new NotImplementedException();
}
