using System.Text.Json.Nodes;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Hooks;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Locking;

/// <summary>Where a lock check reads the current state.</summary>
public enum LockCheckMode
{
    /// <summary>Files on disk (the agent's working state).</summary>
    WorkingTree,

    /// <summary>Staged files, before a commit (git commit-msg hook).</summary>
    Staged,

    /// <summary>The HEAD commit (CI).</summary>
    Head,
}

/// <summary>The three enforcement layers of test locking (P-04): agent hook, git hook, and CI.</summary>
public static class LockCommands
{
    /// <summary>Base branch of the task: the req file's base when in a workshop, else the configured base branch.</summary>
    private static string BaseRef(RepoLocation location, string? baseOption)
    {
        if (baseOption is not null)
        {
            return baseOption;
        }

        var workshop = new Workshop(location.WorktreeTop);
        if (workshop.IsWorkshop && ReqFile.Load(workshop.ReqPath).Base is { Length: > 0 } reqBase)
        {
            return reqBase;
        }

        var config = SforgeConfig.Locate(location);
        var git = new GitRunner(location.WorktreeTop);
        return git.RemoteBranchExists(config.Remote, config.BaseBranch) ? $"{config.Remote}/{config.BaseBranch}" : config.BaseBranch;
    }

    public static Outcome Check(string directory, LockCheckMode mode, string? baseOption, string? messageFile)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var git = new GitRunner(location.WorktreeTop);
        var baseline = LockService.FindBaseline(git, BaseRef(location, baseOption));
        if (baseline is null)
        {
            return Outcome.Ok("No target commit on this branch: nothing is locked yet.", new { locked = 0 });
        }

        var allowed = messageFile is not null && File.Exists(messageFile)
            ? LockService.UnlocksInMessage(File.ReadAllText(messageFile))
            : [];
        FileSource source = mode switch
        {
            LockCheckMode.Staged => new FileSource.Index(),
            LockCheckMode.Head => new FileSource.Commit("HEAD"),
            _ => new FileSource.WorkingTree(),
        };
        var testPaths = SforgeConfig.Locate(location).TestPaths;
        var items = LockService.BaselineItems(git, baseline, testPaths);
        var current = LockService.Snapshot(git, source, baseline.CaseIds, testPaths);
        if (mode != LockCheckMode.Head)
        {
            LockService.RebaselinePendingMerge(git, items, current, baseline.CaseIds, testPaths);
        }

        var violations = LockService.Compare(items, current, allowed);
        return violations.Count == 0
            ? Outcome.Ok(UnchangedMessage(items.Count, baseline),
                new { locked = items.Count, target = baseline.TargetSha, unlocks = baseline.Unlocks.Count })
            : Outcome.Error(LockService.Describe(violations, baseline), new { violations, target = baseline.TargetSha });
    }

    /// <summary>The message of a passing check; it names the changes agreed with Sforge-Unlock since the target.</summary>
    private static string UnchangedMessage(int count, LockBaseline baseline)
    {
        var message = $"{count} locked items unchanged since {baseline.TargetSha[..7]}";
        if (baseline.Unlocks.Count == 0)
        {
            return message + ".";
        }

        var names = baseline.Unlocks.Select(u => u.Name).Distinct(StringComparer.Ordinal).ToList();
        return $"{message}, counting {names.Count} agreed change(s) (Sforge-Unlock): {string.Join(", ", names)}.";
    }

    public static Outcome List(string directory, string? baseOption)
    {
        var location = RepoLocation.Find(directory);
        if (location is null)
        {
            return Outcome.Error($"{directory} is not inside a git repository.");
        }

        var git = new GitRunner(location.WorktreeTop);
        var baseline = LockService.FindBaseline(git, BaseRef(location, baseOption));
        if (baseline is null)
        {
            return Outcome.Ok("No target commit on this branch: nothing is locked yet.", new { items = Array.Empty<LockedItem>() });
        }

        var items = LockService.BaselineItems(git, baseline, SforgeConfig.Locate(location).TestPaths).Values.ToList();
        var lines = items.Select(i => $"{i.Kind,-8} {i.Key}{(i.CaseId is null ? string.Empty : $"  ({i.CaseId})")}");
        return Outcome.Ok($"Locked since {baseline.TargetSha[..7]} ({baseline.TaskId}):\n" + string.Join("\n", lines),
            new { target = baseline.TargetSha, items, unlocks = baseline.Unlocks });
    }

    /// <summary>
    /// PreToolUse for Edit, Write, and MultiEdit: asks the developer before an edit changes a locked item.
    /// Returns the hook output JSON, or null to allow.
    /// </summary>
    public static string? PreEdit(string inputJson)
    {
        try
        {
            var input = JsonNode.Parse(inputJson);
            var tool = input?["tool_name"]?.GetValue<string>();
            var toolInput = input?["tool_input"];
            var filePath = toolInput?["file_path"]?.GetValue<string>();
            if (filePath is null || tool is not ("Edit" or "Write" or "MultiEdit"))
            {
                return null;
            }

            // Only test source can hold locked items; everything else passes without starting git.
            var isSource = TestLocator.IsCSharp(filePath) || TestLocator.IsC(filePath);
            if (!isSource)
            {
                return null;
            }

            var folder = Path.GetDirectoryName(filePath);
            var location = folder is null ? null : RepoLocation.Find(Directory.Exists(folder) ? folder : input?["cwd"]?.GetValue<string>() ?? folder);
            if (location is null)
            {
                return null;
            }

            // The project files on disk decide whether the file is test code, without listing the repository.
            var relative = Path.GetRelativePath(location.WorktreeTop, filePath).Replace('\\', '/');
            var testPaths = SforgeConfig.Locate(location).TestPaths;
            if (!TestScope.OnDisk(location.WorktreeTop, testPaths).IsTest(relative))
            {
                return null;
            }

            var git = new GitRunner(location.WorktreeTop);
            var baseline = LockService.FindBaseline(git, BaseRef(location, null));
            if (baseline is null)
            {
                return null;
            }

            var before = File.Exists(filePath) ? File.ReadAllText(filePath) : string.Empty;
            var after = Apply(tool, toolInput!, before);
            if (after is null)
            {
                return null;
            }

            var current = LockService.Snapshot(git, new FileSource.WorkingTree(), baseline.CaseIds, testPaths,
                new Dictionary<string, string?> { [relative] = after });
            var items = LockService.BaselineItems(git, baseline, testPaths);
            LockService.RebaselinePendingMerge(git, items, current, baseline.CaseIds, testPaths);
            var violations = LockService.Compare(items, current, [])
                .Where(v => v.Key == relative || v.Key.StartsWith(relative + "::", StringComparison.Ordinal))
                .ToList();
            if (violations.Count == 0)
            {
                return null;
            }

            return ClaudeHooks.AskJson([new Guard.GuardFinding("locked-test", LockService.Describe(violations, baseline))]);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The file content after the edit, or null when the input cannot be applied.</summary>
    private static string? Apply(string tool, JsonNode input, string before)
    {
        switch (tool)
        {
            case "Write":
                return input["content"]?.GetValue<string>();
            case "Edit":
                return ApplyOne(before, input);
            case "MultiEdit":
                var text = before;
                foreach (var edit in input["edits"]?.AsArray() ?? [])
                {
                    text = edit is null ? text : ApplyOne(text, edit) ?? text;
                }

                return text;
            default:
                return null;
        }
    }

    private static string? ApplyOne(string text, JsonNode edit)
    {
        var oldString = edit["old_string"]?.GetValue<string>();
        var newString = edit["new_string"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrEmpty(oldString))
        {
            return null;
        }

        var all = edit["replace_all"]?.GetValue<bool>() ?? false;
        if (all)
        {
            return text.Replace(oldString, newString, StringComparison.Ordinal);
        }

        var index = text.IndexOf(oldString, StringComparison.Ordinal);
        return index < 0 ? null : text[..index] + newString + text[(index + oldString.Length)..];
    }
}
