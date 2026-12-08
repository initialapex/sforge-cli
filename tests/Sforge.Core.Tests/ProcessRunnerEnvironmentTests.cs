using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

/// <summary>Tests that change this process's environment run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
    public const string Name = "process-environment";
}

[Collection(ProcessEnvironmentCollection.Name)]
public class ProcessRunnerEnvironmentTests
{
    [Fact]
    [Trait("AC", "meeting.role-env-process")]
    public void RoleProcess_StartsWithoutTheHostVariables_AndWithTheSpecEnvironment()
    {
        string[] names = ["CLAUDECODE", "CLAUDE_CODE_HOST_SESSION_ID"];
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("CLAUDECODE", "1");
            Environment.SetEnvironmentVariable("CLAUDE_CODE_HOST_SESSION_ID", "probe-host");

            var result = new ProcessRunner().Run(
                new ProcessSpec(
                    "cmd.exe",
                    ["/c", "set"],
                    new Dictionary<string, string> { [Participants.RoleVariable] = "verifier" },
                    Path.GetTempPath()),
                TimeSpan.FromSeconds(30));

            Assert.Equal(0, result.ExitCode);
            var lines = result.Output;
            Assert.DoesNotContain(lines, l => l.StartsWith("CLAUDECODE=", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(lines, l => l.StartsWith("CLAUDE_CODE_HOST_SESSION_ID=", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("SFORGE_ROLE=verifier", lines);
            Assert.Contains(lines, l => l.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (var (name, value) in saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
