using System.Diagnostics;
using System.Text;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Tasks;

namespace Sforge.Core.Locking;

/// <summary>Result of running the tests of one acceptance case at target time.</summary>
public sealed record TargetRun(string CaseId, int ExitCode, string Verdict, string LogPath);

/// <summary>
/// <c>sforge target</c> (P-02, P-04, T3-f): checks that every <c>auto</c> case has a tagged test, runs
/// each case's tests to see them fail for the expected reason, and commits them with the
/// <c>Sforge-Target</c> trailer, which starts the lock.
/// </summary>
public static class TargetCommand
{
    /// <summary>Runs one case's tests and returns the exit code and the combined output.</summary>
    public delegate (int ExitCode, string Output) TestRunner(string workingDirectory, string command);

    public static Outcome Run(string directory, TestRunner? runner = null)
    {
        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return Outcome.Error($"{directory} is not inside a workshop.");
        }

        runner ??= RunShell;
        var req = ReqFile.Load(workshop.ReqPath);
        var cases = ReqDocument.Section(req.Body, "Acceptance")?.Entries ?? [];
        var autoIds = cases.Where(c => c.Field("level") == "auto").Select(c => c.Name).ToList();
        if (autoIds.Count == 0)
        {
            return Outcome.Error("No auto case in Acceptance: nothing to lock. Mark the target step n/a with a reason instead.");
        }

        var git = new GitRunner(workshop.WorktreePath);
        var config = SforgeConfig.Locate(Repo.RepoLocation.Find(workshop.WorktreePath)!.MainRoot);
        var files = LockService.TestFiles(git, new FileSource.WorkingTree(), config.TestPaths);
        var tagged = TestLocator.FindTagged(files, autoIds);
        var missing = autoIds.Where(id => tagged.All(t => t.CaseId != id)).ToList();
        if (missing.Count > 0)
        {
            return Outcome.Error("These auto cases have no tagged test:\n- " + string.Join("\n- ", missing)
                + "\nTag tests with [Trait(\"AC\", \"<id>\")], [TestCategory(\"<id>\")], [Property(\"AC\", \"<id>\")], or a C test name that contains the id."
                + "\nTests count only in test code: a project that references a test framework, or testPaths in .sforge.json.",
                new { missing });
        }

        // A refactor locks characterization tests, which pass already; every other type expects red.
        var expectPass = req.Type == "refactor";
        var logFolder = Path.Combine(workshop.LocalFolder, "evidence", "target");
        Directory.CreateDirectory(logFolder);
        var runs = new List<TargetRun>();
        foreach (var id in autoIds)
        {
            var test = tagged.First(t => t.CaseId == id);
            var command = CommandFor(test, id, workshop.WorktreePath, config);
            var logPath = Path.Combine(logFolder, id + ".log");
            if (command is null)
            {
                File.WriteAllText(logPath, "No test command for this test framework; run it by hand.\n");
                runs.Add(new TargetRun(id, -1, "not run: set testCommand in .sforge.json", logPath));
                continue;
            }

            var (exitCode, output) = runner(workshop.WorktreePath, command);
            File.WriteAllText(logPath, $"$ {command}\n{output}");
            runs.Add(new TargetRun(id, exitCode, Judge(exitCode, output, expectPass), logPath));
        }

        var bad = runs.Where(r => r.Verdict != "ok").ToList();
        if (bad.Count > 0)
        {
            return Outcome.Error("The target is not ready:\n- " + string.Join("\n- ", bad.Select(r => $"{r.CaseId}: {r.Verdict} (log: {r.LogPath})")),
                new { runs });
        }

        // Commit everything of the target phase (stubs and tests) with the trailers that start the lock.
        git.Run("add", "-A");
        if (git.TryRun("diff", "--cached", "--quiet").Success)
        {
            return Outcome.Error("Nothing to commit: the stubs and tests must be new or changed in this commit.");
        }

        var message = new StringBuilder();
        message.Append(CultureInvariant($"test: lock the acceptance tests of {req.Id}\n\n"));
        message.Append(expectPass ? "The tests describe current behavior and pass.\n\n" : "The tests fail until the implementation exists.\n\n");
        message.Append(CultureInvariant($"{LockService.TargetTrailer}: {req.Id}\n"));
        foreach (var id in autoIds)
        {
            message.Append(CultureInvariant($"{LockService.CaseTrailer}: {id}\n"));
        }

        var messageFile = Path.Combine(workshop.LocalFolder, "target-message.txt");
        File.WriteAllText(messageFile, message.ToString());
        var commit = git.TryRun("commit", "-q", "-F", messageFile);
        if (!commit.Success)
        {
            return Outcome.Error("git commit failed: " + commit.StdErr.Trim(), new { runs });
        }

        WorkshopCommands.SetPhase(workshop.WorktreePath, Phases.Implement);
        var sha = git.Run("rev-parse", "HEAD").Output;
        return Outcome.Ok($"Locked {autoIds.Count} case(s) in {sha[..7]}; phase: implement. Logs: {logFolder}",
            new { commit = sha, runs });
    }

    private static string CultureInvariant(FormattableString text) => FormattableString.Invariant(text);

    /// <summary>The command that runs one case: the configured template, or dotnet test with a filter.</summary>
    internal static string? CommandFor(TaggedTest test, string caseId, string worktree, SforgeConfig config)
    {
        if (config.TestCommand is { Length: > 0 } template)
        {
            return template.Replace("{case}", caseId, StringComparison.Ordinal)
                .Replace("{case_c}", TestLocator.CName(caseId), StringComparison.Ordinal);
        }

        if (test.Framework == "c")
        {
            return null;
        }

        var filter = test.Framework == "mstest" ? $"TestCategory={caseId}" : $"AC={caseId}";
        var project = NearestProject(Path.Combine(worktree, test.Path));
        var target = project is null ? string.Empty : $"\"{Path.GetRelativePath(worktree, project)}\" ";
        return $"dotnet test {target}--nologo --filter \"{filter}\"";
    }

    private static string? NearestProject(string file)
    {
        var dir = Path.GetDirectoryName(file);
        while (dir is not null)
        {
            var project = Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault();
            if (project is not null)
            {
                return project;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    /// <summary>"ok" when the run ended the way the target phase needs, otherwise the reason.</summary>
    internal static string Judge(int exitCode, string output, bool expectPass)
    {
        if (output.Contains("error CS", StringComparison.Ordinal) || output.Contains("Build FAILED", StringComparison.OrdinalIgnoreCase)
            || output.Contains("build failed", StringComparison.OrdinalIgnoreCase))
        {
            return "the build failed: the tests must compile (use stubs) and fail at run time";
        }

        if (output.Contains("No test matches the given testcase filter", StringComparison.Ordinal)
            || output.Contains("No test is available", StringComparison.Ordinal))
        {
            return "no test ran for this case";
        }

        if (expectPass)
        {
            return exitCode == 0 ? "ok" : "a characterization test fails: it must describe the current behavior";
        }

        return exitCode != 0 ? "ok" : "the test passes already: it does not describe new behavior";
    }

    private static (int, string) RunShell(string workingDirectory, string command)
    {
        var info = new ProcessStartInfo("cmd.exe", $"/d /s /c \"{command}\"")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result + stderr.Result);
    }
}
