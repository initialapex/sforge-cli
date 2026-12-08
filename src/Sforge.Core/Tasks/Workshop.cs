namespace Sforge.Core.Tasks;

/// <summary>
/// Paths of one workshop: a task worktree with its local, untracked <c>.sforge</c> folder
/// that holds the req file and the per-session state files (W-03, T3-b, T3-f).
/// </summary>
public sealed record Workshop(string WorktreePath)
{
    public const string LocalFolderName = ".sforge";
    public const string ReqFileName = "req.md";

    public string LocalFolder => Path.Combine(WorktreePath, LocalFolderName);

    public string ReqPath => Path.Combine(LocalFolder, ReqFileName);


    /// <summary>True when the folder holds a req file, which marks it as a workshop.</summary>
    public bool IsWorkshop => File.Exists(ReqPath);
}
