namespace Sforge.Core.Meeting;

/// <summary>The pre-edit hook's role check (role-access): a role edits only what its access allows.</summary>
public static class RoleAccessCheck
{
    /// <summary>The hook output that denies the edit, or null when the role may make it (or no role is set).</summary>
    public static string? PreEdit(string inputJson, Func<string, string?> env) => throw new NotImplementedException();
}
