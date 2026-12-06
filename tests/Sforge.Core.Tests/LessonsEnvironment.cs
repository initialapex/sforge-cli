using System.Runtime.CompilerServices;
using Sforge.Core.Lessons;

namespace Sforge.Core.Tests;

/// <summary>Points the lessons store of the whole test run at a temp folder, never at the developer's own.</summary>
internal static class LessonsEnvironment
{
    public static string Root { get; } =
        Path.Combine(Path.GetTempPath(), "sforge-tests", "lessons-" + Guid.NewGuid().ToString("N")[..8]);

    [ModuleInitializer]
    internal static void Initialize() => Environment.SetEnvironmentVariable(LessonStore.RootVariable, Root);
}
