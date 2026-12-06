using System.Text.RegularExpressions;

namespace Sforge.Core.Guard;

/// <summary>Context that some rules need, such as the branch checked out where the command runs.</summary>
public sealed record GuardContext(IReadOnlyList<string> ProtectedBranches, string? CurrentBranch);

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
        "-ob", "--optionbytes", "-e", "recover",
    ];

    /// <summary>Cheap pre-check: false means no rule can match, so the full classification can be skipped.</summary>
    public static bool MayMatch(string commandLine) =>
        TriggerWords.Any(w => commandLine.Contains(w, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<GuardFinding> Classify(string commandLine, GuardContext context)
    {
        var findings = new List<GuardFinding>();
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
                    ClassifyGit(args, context, findings);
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

        return findings;
    }

    private static void ClassifyGit(List<string> args, GuardContext context, List<GuardFinding> findings)
    {
        var index = SkipGitGlobalOptions(args);
        if (index >= args.Count)
        {
            return;
        }

        var sub = args[index];
        var rest = args.Skip(index + 1).ToList();
        switch (sub)
        {
            case "push":
                ClassifyPush(rest, context, findings);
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

    /// <summary>Skips git options that come before the subcommand, such as <c>-C path</c>.</summary>
    private static int SkipGitGlobalOptions(List<string> args)
    {
        var i = 0;
        while (i < args.Count && args[i].StartsWith('-'))
        {
            i += args[i] is "-C" or "-c" or "--git-dir" or "--work-tree" or "--namespace" ? 2 : 1;
        }

        return i;
    }

    private static void ClassifyPush(List<string> args, GuardContext context, List<GuardFinding> findings)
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
        }
    }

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
    private static IReadOnlyList<string> UnwrapInterpreter(IReadOnlyList<string> words)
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
