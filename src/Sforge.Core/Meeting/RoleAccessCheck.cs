using System.Text.Json;
using System.Text.Json.Nodes;
using Sforge.Core.Config;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Meeting;

/// <summary>The pre-edit hook's role check (role-access): a role edits only what its access allows.</summary>
public static class RoleAccessCheck
{
    /// <summary>The hook output that denies the edit, or null when the role may make it (or no role is set).</summary>
    public static string? PreEdit(string inputJson, Func<string, string?> env)
    {
        var roleName = env(Participants.RoleVariable);
        if (string.IsNullOrWhiteSpace(roleName))
        {
            return null;
        }

        try
        {
            var input = JsonNode.Parse(inputJson);
            var filePath = input?["tool_input"]?["file_path"]?.GetValue<string>()
                           ?? input?["tool_input"]?["notebook_path"]?.GetValue<string>();
            var cwd = input?["cwd"]?.GetValue<string>();
            if (filePath is null || cwd is null)
            {
                return null;
            }

            var location = RepoLocation.Find(cwd);
            if (location is null)
            {
                return null;
            }

            var (roles, _) = RoleCatalog.Resolve(SforgeConfig.Locate(location));
            var role = roles.FirstOrDefault(r => r.Name == roleName.Trim());
            if (role is null)
            {
                // A role that the settings no longer define may only read.
                role = new RoleDefinition(roleName.Trim(), roleName.Trim(), RoleAccess.Read, null, []);
            }

            var full = Path.GetFullPath(filePath, cwd);
            var allowed = role.Access switch
            {
                RoleAccess.Code => true,
                RoleAccess.Scratch => IsUnder(full, Path.Combine(location.WorktreeTop, Workshop.LocalFolderName, "scratch")),
                _ => false,
            };
            return allowed ? null : DenyJson(role, full);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsUnder(string path, string folder)
    {
        var prefix = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string DenyJson(RoleDefinition role, string path)
    {
        var where = role.Access == RoleAccess.Scratch ? "only files under .sforge/scratch/" : "no files";
        var reason = $"sforge: the role {role.Name} has {role.AccessKey} access and may change {where}; " +
                     $"{path} is outside it. Describe the change in the thread instead (sforge thread post).";
        return new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["permissionDecision"] = "deny",
                ["permissionDecisionReason"] = reason,
            },
        }.ToJsonString();
    }
}
