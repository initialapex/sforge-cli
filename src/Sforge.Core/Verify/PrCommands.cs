using System.Text;
using Sforge.Core.Git;
using Sforge.Core.Locking;
using Sforge.Core.Tasks;

namespace Sforge.Core.Verify;

/// <summary><c>sforge check pr</c> and <c>sforge pr body</c> (T4-6, T4-7, W-08c).</summary>
public static class PrCommands
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".mp4", ".mov", ".webm"];

    /// <summary>The conditions for opening a PR; an empty list means it may open.</summary>
    public static IReadOnlyList<string> Problems(Workshop workshop) => Evaluate(workshop).Problems;

    private static (IReadOnlyList<string> Problems, IReadOnlyList<CaseVerification> Cases) Evaluate(Workshop workshop)
    {
        var problems = new List<string>();
        var req = ReqFile.Load(workshop.ReqPath);
        foreach (var open in ReqDocument.Section(req.Body, "Open")?.Entries ?? [])
        {
            problems.Add($"Open question '{open.Name}' is not answered.");
        }

        var head = new GitRunner(workshop.WorktreePath).Run("rev-parse", "HEAD").Output;
        var cases = VerifyList.Evaluate(req, VerifyResults.Load(workshop), head);
        problems.AddRange(cases.Select(c => c.Problem).OfType<string>());

        var locked = LockCommands.Check(workshop.WorktreePath, LockCheckMode.Head, null, null);
        if (locked.ExitCode != ExitCodes.Ok)
        {
            problems.Add(locked.Message);
        }

        problems.AddRange(Submodules.Problems(workshop, req.Base));
        return (problems, cases);
    }

    public static Outcome Check(string directory)
    {
        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return Outcome.Error($"{directory} is not inside a workshop.");
        }

        var (problems, cases) = Evaluate(workshop);
        var carriedCases = VerifyList.CarriedCases(cases).ToList();
        var data = new
        {
            problems,
            carried = carriedCases.Select(c => new { id = c.Id, verifiedCommit = c.Carried.VerifiedCommit, by = c.Carried.By, reason = c.Carried.Reason }).ToList(),
        };
        return problems.Count == 0
            ? Outcome.Ok(string.Join('\n', carriedCases.Select(c => VerifyList.CarriedItem($"'{c.Id}'", c.Carried)).Prepend("The PR may open.")), data)
            : Outcome.Error("The PR may not open yet:\n- " + string.Join("\n- ", problems), data);
    }

    /// <summary>
    /// Writes <c>.sforge/pr-body.md</c>: Why and Verification from the req file, the results, and git;
    /// What changed, Tradeoffs, and Blast Radius as marked gaps for the agent to fill. A rerun keeps filled
    /// and hand-added sections (<see cref="PrBodyMerge"/>).
    /// </summary>
    public static Outcome Body(string directory)
    {
        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return Outcome.Error($"{directory} is not inside a workshop.");
        }

        var req = ReqFile.Load(workshop.ReqPath);
        var git = new GitRunner(workshop.WorktreePath);
        var body = new StringBuilder();

        body.Append("## Why\n\n");
        body.Append(ReqDocument.Section(req.Body, "Goal")?.Content).Append("\n\n");
        foreach (var decision in ReqDocument.Section(req.Body, "Decisions")?.Entries ?? [])
        {
            body.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"- **{decision.Name}**: {decision.Field("decision")} ({decision.Field("by") ?? "developer"}: {decision.Field("why")})\n");
        }

        // issue-to-task: a task started from an issue names it, so the PR links (and on merge closes) the issue.
        if (Issues.IssueNumber.FromUrl(req.Get(Issues.IssueCommands.ReqKey)) is { } issue)
        {
            body.Append(System.Globalization.CultureInfo.InvariantCulture, $"\nCloses #{issue}\n");
        }

        body.Append("\n## What changed\n\n<!-- sforge: fill in the behavior that changed, not a file list. -->\n\n");
        body.Append("## Tradeoffs\n\n<!-- sforge: rejected alternatives a reviewer would ask about; delete this section if none. -->\n\n");
        body.Append("## Blast Radius\n\n<!-- sforge: other features this could affect; delete this section if none. -->\n\n");

        body.Append("## Verification\n\n| Case | Level | Result | Commit | By | Evidence |\n|------|-------|--------|--------|----|----------|\n");
        var latest = VerifyResults.Load(workshop).Latest();
        var attachments = new List<string>();
        var carriedItems = new List<string>();
        foreach (var entry in ReqDocument.Section(req.Body, "Acceptance")?.Entries ?? [])
        {
            if (latest.TryGetValue(entry.Name, out var r))
            {
                body.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"| `{entry.Name}` | {r.Level} | {r.Result}{(r.Carried is null ? string.Empty : " (carried)")}{(r.Note is null ? string.Empty : $": {r.Note}")} | {r.VerifiedCommit[..7]} | {r.By} | {r.Evidence ?? "-"} |\n");
                attachments.AddRange(EvidenceImages(workshop, r.Evidence));
                if (r.Carried is not null)
                {
                    carriedItems.Add(VerifyList.CarriedItem($"`{entry.Name}`", r.Carried));
                }
            }
            else
            {
                body.Append(System.Globalization.CultureInfo.InvariantCulture, $"| `{entry.Name}` | {entry.Field("level")} | not verified | - | - | - |\n");
            }
        }

        if (carriedItems.Count > 0)
        {
            body.Append("\nCarried over from an earlier commit, because the changes since then do not affect the case:\n\n");
            body.AppendJoin('\n', carriedItems).Append('\n');
        }

        var baseline = LockService.FindBaseline(git, req.Base ?? "develop");
        if (baseline is not null)
        {
            var target = git.Run("log", "-1", "--format=%h %s", baseline.TargetSha).Output;
            body.Append(System.Globalization.CultureInfo.InvariantCulture, $"\nFailing tests first: `{target}`.\n");
            var after = git.Run("log", "--first-parent", "--no-merges", "--format=%h %s", $"{baseline.TargetSha}..HEAD").Output;
            if (after.Length > 0)
            {
                body.Append("Then:\n\n");
                foreach (var line in after.Split('\n').Reverse())
                {
                    body.Append(System.Globalization.CultureInfo.InvariantCulture, $"- `{line.Trim()}`\n");
                }
            }

            if (baseline.Unlocks.Count > 0)
            {
                body.Append("\nLocked tests changed after the target, with the developer's agreement:\n\n");
                foreach (var (sha, name, reason) in baseline.Unlocks)
                {
                    body.Append(System.Globalization.CultureInfo.InvariantCulture, $"- `{name}` in {sha[..7]}: {reason}\n");
                }
            }
        }

        body.Append(System.Globalization.CultureInfo.InvariantCulture, $"\nTask: `{req.Id}`\n");
        var path = Path.Combine(workshop.LocalFolder, "pr-body.md");
        // A rerun merges into the existing file instead of overwriting what was filled or added by hand.
        File.WriteAllText(path, File.Exists(path) ? PrBodyMerge.Merge(File.ReadAllText(path), body.ToString()) : body.ToString());
        var title = $"{req.Type}: {req.Title}";
        return Outcome.Ok($"Wrote {path}. Fill the marked sections, then open the PR with title '{title}'"
            + (attachments.Count > 0 ? $" and attach: {string.Join(", ", attachments)}" : "."),
            new { path, title, attachments });
    }

    private static IEnumerable<string> EvidenceImages(Workshop workshop, string? evidence)
    {
        if (string.IsNullOrEmpty(evidence))
        {
            yield break;
        }

        var full = Path.IsPathRooted(evidence) ? evidence : Path.Combine(workshop.WorktreePath, evidence);
        var files = Directory.Exists(full) ? Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories) : File.Exists(full) ? [full] : [];
        foreach (var file in files.Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())))
        {
            yield return file;
        }
    }
}
