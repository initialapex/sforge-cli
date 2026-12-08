using Sforge.Core.Git;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

namespace Sforge.Core.Hooks;

/// <summary>Entry points for the git hooks that setup installs (T7-4).</summary>
public static class GitHooks
{
    public const string TaskTrailer = "Sforge-Task";

    /// <summary>
    /// commit-msg: in a workshop, appends the trailer <c>Sforge-Task: &lt;id&gt;</c> when it is missing,
    /// so every commit of a task can be found with <c>git log --grep</c> (K-01). It never rejects a commit.
    /// </summary>
    public static Outcome CommitMsg(string workingDirectory, string messageFile)
    {
        var location = RepoLocation.Find(workingDirectory);
        if (location is null)
        {
            return Outcome.Ok("Not in a repository.");
        }

        var workshop = new Workshop(location.WorktreeTop);
        if (!workshop.IsWorkshop)
        {
            return Outcome.Ok("Not in a workshop; no trailer needed.");
        }

        var id = ReqFile.Load(workshop.ReqPath).Id;
        if (string.IsNullOrEmpty(id))
        {
            return Outcome.Ok("The req file has no id; no trailer added.");
        }

        var path = Path.IsPathRooted(messageFile) ? messageFile : Path.Combine(location.WorktreeTop, messageFile);
        var message = File.ReadAllText(path);
        if (message.Contains($"\n{TaskTrailer}:", StringComparison.Ordinal) || message.StartsWith($"{TaskTrailer}:", StringComparison.Ordinal))
        {
            return Outcome.Ok("The trailer is already present.");
        }

        new GitRunner(location.WorktreeTop).Run(
            "interpret-trailers", "--in-place", "--trailer", $"{TaskTrailer}: {id}", path);
        return Outcome.Ok($"Added {TaskTrailer}: {id}.");
    }
}
