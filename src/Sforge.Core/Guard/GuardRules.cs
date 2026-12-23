using System.Text.RegularExpressions;
using Sforge.Core.Config;

namespace Sforge.Core.Guard;

/// <summary>Context that some rules need, such as the branch checked out where the command runs.</summary>
public sealed record GuardContext(IReadOnlyList<string> ProtectedBranches, string? CurrentBranch)
{
    /// <summary>False when the command line does not tell which repository the command acts on.</summary>
    public bool RepositoryKnown { get; init; } = true;

    internal static GuardContext Unknown { get; } = new([], null) { RepositoryKnown = false };

    /// <summary>Why the settings of the repository cannot be read; its protected branches are then not known.</summary>
    public string? SettingsError { get; init; }
}

/// <summary>One reason why a command needs the developer's confirmation.</summary>
public sealed record GuardFinding(string Rule, string Reason);

/// <summary>
/// Classifies commands into class A (irreversible or outward-facing: needs the developer's
/// confirmation) and everything else (T0-2, W-07b, T4-5). Returns the findings for class A;
/// an empty list means the command may run without asking.
/// </summary>
public static partial class GuardRules
{
    [GeneratedRegex(@"^v?\d+\.\d+\.\d+$")]
    private static partial Regex FinalVersionTag();

    [GeneratedRegex(@"^v?\d+\.\d+\.\d+-")]
    private static partial Regex PreReleaseTag();

    /// <summary>Words that at least one rule needs to see. A command without any of them is class C.</summary>
    private static readonly string[] TriggerWords =
    [
        "push", "branch", "gh", "glab", "abandon", "finish", "efuse", "erase", "encrypted", "secure",
        "-ob", "--optionbytes", "-e", "recover", "--discard-uncommitted",
    ];

    /// <summary>Cheap pre-check: false means no rule can match, so the full classification can be skipped.</summary>
    public static bool MayMatch(string commandLine) =>
        TriggerWords.Any(w => commandLine.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The most folders whose repository is read for one line; a line with more asks. Each one starts git several
    /// times, and a hook that runs into its time limit lets the command run.
    /// </summary>
    internal const int MaxFolders = 5;

    public static IReadOnlyList<GuardFinding> Classify(string commandLine, GuardContext context) =>
        Classify(commandLine, null, _ => context);

    /// <summary>
    /// Classifies a line that runs in <paramref name="cwd"/>; <paramref name="contextOf"/> reads the context of a folder
    /// and is called only for a line with a push. The folder of a push is followed through a line that every shell reads
    /// in one way (<see cref="PlainLine"/>). In any other line a push counts in the session's folder, as
    /// <see cref="ClassifyInSession"/> judges it, and in every folder that the line names.
    /// </summary>
    public static IReadOnlyList<GuardFinding> Classify(
        string commandLine, string? cwd, Func<string?, GuardContext> contextOf, ShellKind shell = ShellKind.Unknown)
    {
        if (!commandLine.Contains("push", StringComparison.OrdinalIgnoreCase))
        {
            return ClassifyInSession(commandLine, new GuardContext(new SforgeConfig().ProtectedBranches, null));
        }

        var findings = new List<GuardFinding>();
        var session = new ShellFolder(cwd);
        var seen = new List<IReadOnlyList<string>>();
        ClassifyCommands(commandLine, seen.Add, findings);
        var pushes = PlainLine.Pushes(commandLine, session, shell);
        if (seen.Count > (pushes?.Count ?? 0))
        {
            // Also when the plain way found fewer pushes than the rules see: one of the two read the line wrong, so the
            // pushes of both count.
            var named = FoldersNamedIn(commandLine, session);
            pushes = [.. pushes ?? [], .. seen.Select(args => new GuardedPush(args, named))];
        }

        var contexts = new Dictionary<ShellFolder, GuardContext>();
        foreach (var (args, folders) in pushes ?? [])
        {
            var clean = Clean(args);
            foreach (var folder in folders)
            {
                if (!contexts.TryGetValue(folder, out var context))
                {
                    if (contexts.Count == MaxFolders)
                    {
                        findings.Add(TooManyFolders);
                        break;
                    }

                    context = folder.Known ? contextOf(folder.Path) : GuardContext.Unknown;
                    contexts[folder] = context = context.RepositoryKnown ? context : AnyRepository(contextOf(cwd));
                }

                ClassifyPush(args, context, findings);
                ClassifyPush(clean, context, findings);
            }
        }

        return findings.Distinct().ToList();
    }

    /// <summary>Judges every command of the line by one context, wherever the line goes.</summary>
    public static IReadOnlyList<GuardFinding> ClassifyInSession(string commandLine, GuardContext context)
    {
        var findings = new List<GuardFinding>();
        ClassifyCommands(commandLine, args => ClassifyPush(args, context, findings), findings);
        return findings;
    }

    /// <summary>The repository may be the session's or any other: the protected branches of both count.</summary>
    private static GuardContext AnyRepository(GuardContext session) => session with
    {
        ProtectedBranches = [.. session.ProtectedBranches.Union(new SforgeConfig().ProtectedBranches)],
        CurrentBranch = null,
        RepositoryKnown = false,
    };

    /// <summary>
    /// The session's folder and those of every <c>cd</c> and git option in the line, in whatever construct they stand
    /// and whether they run or not. A folder that is not on disk may be made by the line itself, so it is not known.
    /// Stops after one more than <see cref="MaxFolders"/>.
    /// </summary>
    private static List<ShellFolder> FoldersNamedIn(string commandLine, ShellFolder session)
    {
        List<ShellFolder> folders = [session];
        var tried = new HashSet<(string, int)>();
        foreach (var words in CommandLine.Words(commandLine))
        {
            for (var i = 0; i < words.Count && folders.Count <= MaxFolders; i++)
            {
                // The program can stand behind an opening sign, as in x=$(cd.
                var program = CommandLine.ProgramName(words[i][(words[i].LastIndexOfAny(['(', '{', '`', '"', '=']) + 1)..]);
                if (program != "git" && !ShellFolder.IsMove(program))
                {
                    continue;
                }

                // No folder stands further from its command than this; a line of 50,000 times "cd" stays cheap.
                var args = Clean([.. words.Skip(i + 1).Take(16)]);
                if (tried.Add((program + ' ' + string.Join('\n', args), folders.Count)))
                {
                    var named = folders.Select(f => program == "git" ? ReadGitGlobalOptions(args, f).Folder : f.ChangeTo(args))
                        .Where(f => f.Exists).ToList();
                    folders = [.. folders.Union(named.Count > 0 ? named : [ShellFolder.Unknown])];
                }
            }
        }

        return folders;
    }

    [GeneratedRegex(@"^(?:\d|(?<word>[^<>]*?)[&*]?)[<>]+&?(?<target>.*)$", RegexOptions.Singleline)]
    private static partial Regex Redirect();

    /// <summary>What can close a group around a command and then stands at the end of its last word.</summary>
    private static readonly char[] ClosingSigns = [')', '}', '`'];

    /// <summary>The arguments without redirects, a comment, and the signs that close a group around the command.</summary>
    private static List<string> Clean(IReadOnlyList<string> args)
    {
        var kept = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var word = args[i];
            if (word.StartsWith('#'))
            {
                break;
            }

            if (Redirect().Match(word) is { Success: true } redirect)
            {
                // "> log" is two words, and "main>log" holds an argument.
                i += redirect.Groups["target"].Length == 0 ? 1 : 0;
                word = redirect.Groups["word"].Value;
            }

            word = word.Contains('(') ? word : word.TrimEnd(ClosingSigns);
            if (word.Length > 0)
            {
                kept.Add(word);
            }
        }

        return kept;
    }

    /// <summary>Applies the rules to every command; a push goes to <paramref name="onPush"/> with its arguments.</summary>
    private static void ClassifyCommands(string commandLine, Action<List<string>> onPush, List<GuardFinding> findings)
    {
        foreach (var command in CommandLine.Split(commandLine))
        {
            var words = UnwrapInterpreter(command);
            if (words.Count == 0)
            {
                continue;
            }

            var program = CommandLine.ProgramName(words[0]);
            var args = words.Skip(1).ToList();
            switch (program)
            {
                case "git":
                    ClassifyGit(args, onPush, findings);
                    break;
                case "gh":
                    ClassifyGh(args, findings);
                    break;
                case "glab":
                    if (Has(args, "mr") && Has(args, "merge"))
                    {
                        findings.Add(new("glab-mr-merge", "Merging a merge request is the developer's decision (W-08b)."));
                    }

                    break;
                case "sforge":
                    if (args.FirstOrDefault() == "abandon" && args.Contains("--yes"))
                    {
                        findings.Add(new("sforge-abandon", "Abandoning a task deletes its branch and unmerged commits (W-07a)."));
                    }

                    if (args.FirstOrDefault() == "close" && args.Contains("--discard-uncommitted"))
                    {
                        findings.Add(new("sforge-close-discard", "Closing with --discard-uncommitted deletes files that are in no commit."));
                    }

                    if (args.FirstOrDefault() == "release" && args.ElementAtOrDefault(1) == "finish" && args.Contains("--yes"))
                    {
                        findings.Add(new("sforge-release-finish", "Finishing a release merges into main and develop, tags it, and pushes (W-12)."));
                    }

                    break;
                default:
                    ClassifyHardware(program, args, findings);
                    break;
            }
        }
    }

    private static void ClassifyGit(List<string> args, Action<List<string>> onPush, List<GuardFinding> findings)
    {
        var index = ReadGitGlobalOptions(args, ShellFolder.Unknown).Index;
        if (index >= args.Count)
        {
            return;
        }

        var sub = args[index].TrimEnd(ClosingSigns);
        var rest = args.Skip(index + 1).ToList();
        switch (sub)
        {
            case "push":
                onPush(rest);
                break;
            case "branch":
                var force = rest.Contains("-D")
                    || ((rest.Contains("-d") || rest.Contains("--delete")) && (rest.Contains("-f") || rest.Contains("--force")));
                if (force)
                {
                    findings.Add(new("git-branch-force-delete", "A forced branch delete can lose unmerged commits."));
                }

                break;
        }
    }

    /// <summary>Reads the git options before the subcommand: its index, and the folder that <c>-C</c> makes git act in.</summary>
    internal static (int Index, ShellFolder Folder) ReadGitGlobalOptions(IReadOnlyList<string> args, ShellFolder folder)
    {
        var i = 0;
        var named = true;
        while (i < args.Count && args[i].StartsWith('-'))
        {
            if (args[i] == "-C" && i + 1 < args.Count)
            {
                folder = folder.Enter(args[i + 1]);
            }
            else if (args[i].Split('=')[0] is "--git-dir" or "--work-tree" or "--bare")
            {
                named = false;
            }

            i += args[i] is "-C" or "-c" or "--git-dir" or "--work-tree" or "--namespace" ? 2 : 1;
        }

        return (i, named ? folder : ShellFolder.Unknown);
    }

    private static void ClassifyPush(IReadOnlyList<string> args, GuardContext context, List<GuardFinding> findings)
    {
        var positional = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith('-'))
            {
                positional.Add(arg);
                continue;
            }

            if (arg is "-f" or "--force" || arg.StartsWith("--force-with-lease", StringComparison.Ordinal)
                || arg == "--force-if-includes")
            {
                findings.Add(new("git-push-force", "Force push rewrites history on the remote."));
            }
            else if (arg is "--mirror" or "--all")
            {
                findings.Add(new("git-push-all", $"'{arg}' also pushes the protected branches."));
            }
            else if (arg is "-d" or "--delete")
            {
                findings.Add(new("git-push-delete", "Deleting a remote branch or tag is outward-facing (W-07a)."));
            }
            else if (arg is "--tags" or "--follow-tags")
            {
                findings.Add(new("git-push-tags", $"'{arg}' can push release tags; push a pre-release tag by name instead."));
            }
            else if (arg is "-o" or "--push-option" or "--repo" or "--receive-pack" or "--exec")
            {
                i++;
            }
        }

        // positional[0] is the remote; the rest are refspecs.
        var refspecs = positional.Skip(1).ToList();
        if (refspecs.Count == 0)
        {
            if (context.CurrentBranch is not null && IsProtected(context.CurrentBranch, context))
            {
                findings.Add(new("git-push-protected", $"Pushes the current branch '{context.CurrentBranch}', which is protected."));
            }
            else if (!context.RepositoryKnown)
            {
                findings.Add(UnknownRepository);
            }
            else if (context.SettingsError is not null)
            {
                findings.Add(UnreadableSettings(context.SettingsError));
            }

            return;
        }

        foreach (var refspec in refspecs)
        {
            var spec = refspec;
            if (spec.StartsWith('+'))
            {
                findings.Add(new("git-push-force", $"'{refspec}' is a forced refspec."));
                spec = spec[1..];
            }

            var colon = spec.IndexOf(':');
            if (colon == 0)
            {
                findings.Add(new("git-push-delete", $"'{refspec}' deletes a remote ref."));
                continue;
            }

            var source = colon < 0 ? spec : spec[..colon];
            var destination = colon < 0 ? spec : spec[(colon + 1)..];
            if (destination == "HEAD" || (colon < 0 && source == "HEAD"))
            {
                if (!context.RepositoryKnown)
                {
                    findings.Add(UnknownRepository);
                    continue;
                }

                destination = context.CurrentBranch ?? destination;
            }

            if (destination.StartsWith("refs/tags/", StringComparison.Ordinal) || LooksLikeTag(destination))
            {
                var tag = destination.Replace("refs/tags/", string.Empty);
                if (!PreReleaseTag().IsMatch(tag))
                {
                    findings.Add(new("git-push-release-tag", $"'{tag}' is a release tag; only pre-release tags push without asking (W-07b)."));
                }

                continue;
            }

            var branch = destination.Replace("refs/heads/", string.Empty);
            if (IsProtected(branch, context))
            {
                findings.Add(new("git-push-protected", $"Pushes to the protected branch '{branch}'."));
            }
            else if (context.SettingsError is not null)
            {
                findings.Add(UnreadableSettings(context.SettingsError));
            }
        }
    }

    private static GuardFinding UnknownRepository { get; } = new("git-push-protected",
        "The guard cannot tell in which repository this push runs, so it may push a protected branch; write the folder as a plain path, or name the branch.");

    private static GuardFinding TooManyFolders { get; } = new("git-push-protected",
        $"The line names more than {MaxFolders} folders, too many to check the repository of each push; split the line.");

    private static GuardFinding UnreadableSettings(string error) => new("git-push-protected",
        $"The settings of the repository this push runs in cannot be read, so it may push a protected branch; repair the file. ({error})");

    private static bool LooksLikeTag(string name) =>
        FinalVersionTag().IsMatch(name) || PreReleaseTag().IsMatch(name);

    private static bool IsProtected(string branch, GuardContext context) =>
        context.ProtectedBranches.Contains(branch, StringComparer.Ordinal);

    private static void ClassifyGh(List<string> args, List<GuardFinding> findings)
    {
        if (args.Count < 2)
        {
            return;
        }

        var (group, action) = (args[0], args[1]);
        if (group == "pr" && action == "merge")
        {
            findings.Add(new("gh-pr-merge", "Merging a pull request is the developer's decision (W-08b)."));
        }
        else if (group == "release" && action is "create" or "delete" or "edit" or "upload")
        {
            findings.Add(new("gh-release", "Publishing or changing a release is outward-facing."));
        }
        else if (group == "repo" && action is "create" or "delete" or "edit" or "rename" or "archive")
        {
            findings.Add(new("gh-repo", "Creating or changing a repository is outward-facing."));
        }
    }

    /// <summary>Device actions that cannot be undone or that erase data that cannot be rebuilt (T4-5).</summary>
    private static void ClassifyHardware(string program, List<string> args, List<GuardFinding> findings)
    {
        var lower = args.Select(a => a.ToLowerInvariant()).ToList();
        switch (program)
        {
            case "espefuse":
                if (lower.Any(a => a.StartsWith("burn", StringComparison.Ordinal) || a.EndsWith("_protect_efuse", StringComparison.Ordinal)
                                   || a == "set_flash_voltage"))
                {
                    findings.Add(new("esp-efuse", "Burning or protecting eFuses cannot be undone."));
                }

                break;
            case "idf":
                if (lower.Any(a => a.StartsWith("efuse-", StringComparison.Ordinal) && a is not ("efuse-summary" or "efuse-dump")))
                {
                    findings.Add(new("esp-efuse", "eFuse commands that burn or protect cannot be undone."));
                }

                if (lower.Any(a => a is "erase-flash" or "erase_flash"))
                {
                    findings.Add(new("esp-erase", "Erasing the whole flash also erases NVS and calibration data."));
                }

                if (lower.Any(a => a.StartsWith("encrypted-", StringComparison.Ordinal) || a.StartsWith("secure-", StringComparison.Ordinal)))
                {
                    findings.Add(new("esp-security", "Flash encryption and secure boot can burn eFuses on first use."));
                }

                break;
            case "esptool":
                if (lower.Any(a => a is "erase_flash" or "erase-flash" or "erase_region" or "erase-region"))
                {
                    findings.Add(new("esp-erase", "Erasing flash can delete NVS and calibration data."));
                }

                break;
            case "stm32_programmer_cli":
                if (lower.Any(a => a is "-ob" or "--optionbytes") || HasPair(lower, "-e", "all") || HasPair(lower, "--erase", "all"))
                {
                    findings.Add(new("stm32-option-bytes", "Option bytes (read protection) and full erase can lock or wipe the device."));
                }

                break;
            case "nrfjprog":
                if (lower.Any(a => a is "--recover" or "--eraseall" or "-e"))
                {
                    findings.Add(new("nrf-erase", "Recover and erase-all wipe the device, including UICR."));
                }

                break;
            case "west":
                if (lower.Contains("flash") && lower.Contains("--erase"))
                {
                    findings.Add(new("west-erase", "'west flash --erase' wipes the whole flash."));
                }

                break;
        }
    }

    /// <summary>
    /// Turns <c>python espefuse.py burn_efuse</c> or <c>python -m espefuse burn_efuse</c> into
    /// <c>espefuse burn_efuse</c>, so the tool rules see the real program.
    /// </summary>
    internal static IReadOnlyList<string> UnwrapInterpreter(IReadOnlyList<string> words)
    {
        var program = CommandLine.ProgramName(words[0]);
        if (program is not ("python" or "python3" or "py"))
        {
            return words;
        }

        var i = 1;
        while (i < words.Count && words[i].StartsWith('-') && words[i] != "-m")
        {
            i++;
        }

        if (i < words.Count && words[i] == "-m")
        {
            i++;
        }

        return words.Skip(i).ToArray();
    }

    private static bool Has(List<string> args, string word) => args.Contains(word, StringComparer.Ordinal);

    private static bool HasPair(List<string> args, string option, string value)
    {
        var index = args.IndexOf(option);
        return index >= 0 && index + 1 < args.Count && args[index + 1] == value;
    }
}
