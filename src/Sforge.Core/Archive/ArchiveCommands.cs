using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Core.Archive;

/// <summary>
/// One archived task as <c>sforge archive list</c> prints it (cli-archive-output): the front matter of its workspace.md.
/// <see cref="Status"/> is merged, abandoned, released, or reported; empty values are null.
/// </summary>
public sealed record ArchivedTask(
    string Id,
    string Title,
    string Type,
    string Status,
    DateTimeOffset? Started,
    DateTimeOffset? Closed,
    string? Pr,
    string? Reason,
    string? Branch);

/// <summary>
/// <c>sforge archive show</c>: the archived task, its req file in the shape of <c>req show</c>, and its verification
/// results in the shape of <c>verify list</c>, null when the archive holds no verify.json.
/// </summary>
public sealed record ArchivedTaskDetail(ArchivedTask Workspace, ReqView Req, VerifyListView? Verify);

/// <summary><c>sforge archive list | show</c>: reads the archive of the repository, for the app (APP-23).</summary>
public static class ArchiveCommands
{
    /// <summary>Every archived task of the repository that holds <paramref name="directory"/>, newest closed first.</summary>
    public static Outcome List(string directory) => throw new NotImplementedException();

    /// <summary>One archived task with its req file and verification results; an error when <paramref name="id"/> has none.</summary>
    public static Outcome Show(string directory, string id) => throw new NotImplementedException();
}
