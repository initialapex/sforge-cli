using System.Text.Json;
using Sforge.Core.Lessons;

namespace Sforge.Core.Tests;

public sealed class LessonsRootTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(8));

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sforge-tests", "root-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    private string Folder(string name) => Path.Combine(_folder, name);

    private static Lesson Event(string id, int minutes) =>
        new(id, Now.AddMinutes(minutes), @"C:\repos\a", null, "developer", "probe", "project", "event " + id, null, null);

    private static void Write(string root, string file, params Lesson[] lessons)
    {
        Directory.CreateDirectory(root);
        File.WriteAllLines(Path.Combine(root, file), lessons.Select(l => JsonSerializer.Serialize(l, LessonStore.JsonOptions)));
    }

    private static IEnumerable<string> Ids(string root, string file) => LessonStore.Load(Path.Combine(root, file)).Select(l => l.Id);

    [Fact]
    [Trait("AC", "lessons.user-root")]
    public void RootFor_IsTheProfileFolderUnlessOverridden()
    {
        Assert.Equal(Path.Combine(@"C:\Users\dev", ".sforge", "lessons"), LessonStore.RootFor(null, @"C:\Users\dev"));
        Assert.Equal(Path.Combine(@"C:\Users\dev", ".sforge", "lessons"), LessonStore.RootFor(" ", @"C:\Users\dev"));
        Assert.Equal(@"D:\lessons", LessonStore.RootFor(@"D:\lessons", @"C:\Users\dev"));
    }

    [Fact]
    [Trait("AC", "lessons.migrate-legacy")]
    public void LegacyRoots_AreTheOldFolderAndEveryPackageCopy()
    {
        var local = Folder("local");
        Directory.CreateDirectory(Path.Combine(local, "Packages", "Claude_abc", "LocalCache", "Local", "sforge", "lessons"));
        Directory.CreateDirectory(Path.Combine(local, "Packages", "Other_xyz", "LocalCache", "Local"));

        var roots = LessonStore.LegacyRoots(local);

        Assert.Equal(
            [Path.Combine(local, "sforge", "lessons"), Path.Combine(local, "Packages", "Claude_abc", "LocalCache", "Local", "sforge", "lessons")],
            roots);
    }

    [Fact]
    [Trait("AC", "lessons.migrate-legacy")]
    public void MigrateLegacy_MergesTheOldStoresOnceByIdAndKeepsThem()
    {
        var root = Folder("new");
        var old = Folder("old");
        var package = Folder("package");
        Write(old, "repo-a.jsonl", Event("1", 1), Event("2", 2));
        Write(package, "repo-a.jsonl", Event("3", 3), Event("2", 2));
        Write(package, "repo-b.jsonl", Event("4", 4));
        var before = File.ReadAllText(Path.Combine(package, "repo-a.jsonl"));

        LessonStore.MigrateLegacy(root, [old, package, Folder("missing")]);

        Assert.Equal(["1", "2", "3"], Ids(root, "repo-a.jsonl"));
        Assert.Equal(["4"], Ids(root, "repo-b.jsonl"));
        Assert.Equal(["1", "2"], Ids(old, "repo-a.jsonl"));
        Assert.Equal(before, File.ReadAllText(Path.Combine(package, "repo-a.jsonl")));

        Write(old, "repo-c.jsonl", Event("5", 5));
        LessonStore.MigrateLegacy(root, [old, package]);

        Assert.False(File.Exists(Path.Combine(root, "repo-c.jsonl")));
        Assert.Equal(["1", "2", "3"], Ids(root, "repo-a.jsonl"));
    }
}
