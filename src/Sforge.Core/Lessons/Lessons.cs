namespace Sforge.Core.Lessons;

/// <summary>One correction event (T6): what went wrong, where, and how it was found.</summary>
public sealed record Lesson(
    string Id,
    DateTimeOffset Time,
    string Repo,
    string? Task,
    string Source,
    string Kind,
    string Scope,
    string What,
    string? Where,
    string? Fix);

/// <summary>The events of one kind, for <c>sforge lessons list</c>.</summary>
public sealed record LessonGroup(
    string Kind,
    string Scope,
    int Count,
    bool Repeated,
    DateTimeOffset Last,
    IReadOnlyList<string> Ids);

/// <summary>The fields of <c>sforge lessons add</c>.</summary>
public sealed record LessonInput(string? Kind, string? Scope, string? What, string? Where, string? Fix);

/// <summary>
/// The local lessons store: one JSON-lines file per repository in <c>%LOCALAPPDATA%\sforge\lessons</c>,
/// never committed (T6-2).
/// </summary>
public static class LessonStore
{
    public const string RootVariable = "SFORGE_LESSONS_DIR";

    public static string DefaultRoot() => throw new NotImplementedException();

    public static string RepoKey(string mainRoot) => throw new NotImplementedException();

    public static string FileFor(string root, string mainRoot) => throw new NotImplementedException();

    public static IReadOnlyList<Lesson> Load(string file) => throw new NotImplementedException();
}

/// <summary><c>sforge lessons add | list | export</c>, and the events the CLI records by itself (T6-5).</summary>
public static class LessonCommands
{
    public static Outcome Add(string directory, string root, LessonInput input, DateTimeOffset now) =>
        throw new NotImplementedException();

    public static Outcome List(string directory, string root, string? task) => throw new NotImplementedException();

    public static Outcome Export(string root, string folder, bool dryRun, DateTimeOffset now) =>
        throw new NotImplementedException();
}
