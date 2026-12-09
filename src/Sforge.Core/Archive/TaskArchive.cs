using Sforge.Core.Config;
using Sforge.Core.Tasks;

namespace Sforge.Core.Archive;

/// <summary>How a task ended, the <c>status</c> of its archive.</summary>
public enum ArchiveStatus
{
    Merged,
    Abandoned,
    Released,
}

/// <summary>The merged pull request URL of <paramref name="branch"/>, or null when there is none or the lookup fails.</summary>
public delegate string? PullRequestUrlLookup(string mainRoot, string branch);

/// <summary>
/// The archive of a task (ROLE-06 to ROLE-09): <c>&lt;archive root&gt;/&lt;task id&gt;/</c> with workspace.md, req.md,
/// one meeting record per thread, and the scratch files the threads refer to. Written before the worktree goes.
/// </summary>
public static class TaskArchive
{
    /// <summary>The archive root of the repository whose main checkout is <paramref name="mainRoot"/>.</summary>
    public static string RootFor(SforgeConfig config, string mainRoot) => throw new NotImplementedException();

    /// <summary>Writes the archive of <paramref name="workshop"/>; an error outcome when it cannot.</summary>
    public static Outcome Write(string mainRoot, SforgeConfig config, WorkshopInfo workshop, ArchiveStatus status,
        string? reason, string? pullRequest, DateTimeOffset now) => throw new NotImplementedException();
}
