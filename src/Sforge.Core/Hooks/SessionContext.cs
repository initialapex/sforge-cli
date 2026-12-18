using System.Text;
using System.Text.Json.Nodes;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Hooks;

/// <summary>
/// SessionStart hook (T0-4b): in a repository where sforge is set up, adds the core rules to the
/// session; inside a workshop it also adds the task's req summary so the session resumes it.
/// It runs on start, resume, clear, and after compaction, so the rules survive a long session.
/// </summary>
public static class SessionContext
{
    public static string? Build(string? cwd, string? executablePath)
    {
        try
        {
            if (string.IsNullOrEmpty(cwd))
            {
                return null;
            }

            var location = RepoLocation.Find(cwd);
            if (location is null || !SforgeConfig.IsSetUp(location.MainRoot))
            {
                return null;
            }

            RefreshExecutablePath(location.MainRoot, executablePath);

            var text = new StringBuilder();
            text.AppendLine("sforge is set up in this repository. Core rules:");
            text.AppendLine("- Start or resume every non-trivial code change with /sforge:forge. It runs the task in its own worktree: spec, target (locked tests), implement, verify, integrate, PR.");
            text.AppendLine("- Class A actions (push to develop or main, release tags, force push, PR merge, deleting unmerged work, eFuse or full flash erase) need the developer's confirmation; hooks enforce this.");
            text.AppendLine("- Class B decisions (scope, user-visible behavior, framework, architecture, data flow, interfaces) belong to the developer: propose with reasons, ask in one batch.");
            text.AppendLine("- Class C work (code, tests, local commits, task branch pushes, prototypes) proceeds without asking; report it afterwards.");
            text.AppendLine("- Never edit the locked tests of a task. Never claim done without evidence from the real artifact.");
            var exe = string.IsNullOrEmpty(executablePath) ? "sforge" : executablePath.Replace('\\', '/');
            text.AppendLine($"- When the developer corrects you, or declines a confirmation, record it at once: \"{exe}\" lessons add --kind <slug> --scope <project|sforge> --what \"...\" (/sforge:lessons says how). A kind that repeats gets a structural fix.");
            text.Append(LanguageRule(location));

            var workshop = new Workshop(location.WorktreeTop);
            if (workshop.IsWorkshop)
            {
                var req = ReqFile.Load(workshop.ReqPath);
                text.AppendLine();
                text.AppendLine($"This session is inside the workshop {req.Id} ({req.Type}, phase: {req.Phase}): \"{req.Title}\".");
                text.AppendLine($"Its req file is {workshop.ReqPath}. Resume this task with /sforge:forge before doing anything else; do not redo finished steps.");
            }
            else
            {
                var workshops = TaskService.FindWorkshops(location.MainRoot);
                if (workshops.Count > 0)
                {
                    text.AppendLine();
                    text.AppendLine($"Unfinished workshops: {string.Join(", ", workshops.Select(w => $"{w.Id} ({w.Phase})"))}. Run /sforge:forge without a goal to list them.");
                }
            }

            var output = new JsonObject
            {
                ["hookSpecificOutput"] = new JsonObject
                {
                    ["hookEventName"] = "SessionStart",
                    ["additionalContext"] = text.ToString().TrimEnd(),
                },
            };
            return output.ToJsonString();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// developer-language: the rule lines for the language set in <c>.sforge.json</c>, the line that says the file
    /// could not be read, or empty when no language is set.
    /// </summary>
    internal static string LanguageRule(RepoLocation location) => throw new NotImplementedException();

    /// <summary>
    /// Keeps the git hooks pointed at the current executable: a plugin update moves the executable
    /// to a new cache folder, and the old path in the local git config would stop the git hooks.
    /// </summary>
    internal static void RefreshExecutablePath(string mainRoot, string? executablePath)
    {
        if (string.IsNullOrEmpty(executablePath))
        {
            return;
        }

        var git = new GitRunner(mainRoot);
        var stored = git.TryRun("config", "--local", "--get", "sforge.exe");
        var exe = executablePath.Replace('\\', '/');
        if (stored.Success && stored.Output != exe)
        {
            git.TryRun("config", "--local", "sforge.exe", exe);
        }
    }
}
