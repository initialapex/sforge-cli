using System.Text.Json.Nodes;
using Sforge.Core.Config;
using Sforge.Core.Git;
using Sforge.Core.Locking;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>Which files the test lock treats as test code: test projects, the path rule, and the testPaths setting.</summary>
public sealed class LockScopeTests : IDisposable
{
    private const string XunitProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.3\" /></ItemGroup></Project>";

    private const string NunitProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"NUnit\" Version=\"4.2.2\" /></ItemGroup></Project>";

    private const string ToolProject =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>";

    private const string AddTest =
        """
        using Xunit;

        public class AddTests
        {
            [Fact]
            [Trait("AC", "calc.add")]
            public void Add_ReturnsSum() => Assert.Equal(Fixture.Value, Calc.Add(2, 3));
        }
        """;

    private const string MulSpec =
        """
        using NUnit.Framework;

        public class MulSpecs
        {
            [Test]
            [Property("AC", "calc.mul")]
            public void Mul_ReturnsProduct() => Assert.That(Calc.Mul(2, 3), Is.EqualTo(6));
        }
        """;

    private const string TestFixture = "public static class Fixture { public static int Value => 5; }";

    private const string ToolFixture = "public static class Fixture { public static int Value => 7; }";

    private readonly TempRepo _repo = new();
    private readonly string _worktree;

    public LockScopeTests()
    {
        _repo.SetUpSforge();
        TaskService.Start(new StartOptions(_repo.Root, "feat", "scope", null, null, new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero)));
        _worktree = Path.Combine(_repo.Root, ".claude", "worktrees", "20261207-scope");
        Write("src/Calc.cs", "public static class Calc { public static int Add(int a, int b) => throw new System.NotImplementedException(); public static int Mul(int a, int b) => throw new System.NotImplementedException(); }");
    }

    public void Dispose() => _repo.Dispose();

    private void Cases(params string[] ids)
    {
        var req = new Workshop(_worktree).ReqPath;
        var cases = string.Concat(ids.Select(id => $"### {id}\n- level: auto\n- steps:\n  1. a -> b\n\n"));
        File.WriteAllText(req, File.ReadAllText(req).Replace("## Acceptance\n\n", "## Acceptance\n\n" + cases));
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_worktree, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    /// <summary>Sets testPaths in the main checkout's settings, which every task reads.</summary>
    private void TestPaths(string json)
    {
        var text = new GitRunner(_repo.Root).Run("show", "develop:" + SforgeConfig.FileName).StdOut;
        var config = JsonNode.Parse(text)!.AsObject();
        config["testPaths"] = JsonNode.Parse(json);
        // The task branch carries its own settings, and a worktree reads its own file first.
        File.WriteAllText(Path.Combine(_worktree, SforgeConfig.FileName), config.ToJsonString());
    }

    private Outcome Target() => TargetCommand.Run(_worktree, (_, _) => (1, "Failed: NotImplementedException"));

    private string EditInput(string path, string from, string to) => new JsonObject
    {
        ["tool_name"] = "Edit",
        ["cwd"] = _worktree,
        ["tool_input"] = new JsonObject { ["file_path"] = Path.Combine(_worktree, path), ["old_string"] = from, ["new_string"] = to },
    }.ToJsonString();

    private void Replace(string path, string from, string to)
    {
        var full = Path.Combine(_worktree, path);
        File.WriteAllText(full, File.ReadAllText(full).Replace(from, to));
    }

    [Fact]
    [Trait("AC", "lock.project-scope")]
    public void OnlyTestProjects_AreLocked()
    {
        Cases("calc.add", "calc.mul");
        Write("tests/Calc.Tests/Calc.Tests.csproj", XunitProject);
        Write("tests/Calc.Tests/AddTests.cs", AddTest);
        Write("tests/Calc.Tests/Fixture.cs", TestFixture);
        Write("tests/Tools/Tools.csproj", ToolProject);
        Write("tests/Tools/Fixture.cs", ToolFixture);
        Write("src/Calc.Specs/Calc.Specs.csproj", NunitProject);
        Write("src/Calc.Specs/MulSpecs.cs", MulSpec);

        var target = Target();
        Assert.True(target.ExitCode == ExitCodes.Ok, target.Message);

        var list = LockCommands.List(_worktree, null).Message;
        Assert.Contains("tests/Calc.Tests/AddTests.cs::AddTests.Add_ReturnsSum", list);
        Assert.Contains("tests/Calc.Tests/Fixture.cs::Fixture", list);
        Assert.Contains("src/Calc.Specs/MulSpecs.cs::MulSpecs.Mul_ReturnsProduct", list);
        Assert.DoesNotContain("tests/Tools", list);

        // The tool project changes freely, in the hook and in the check.
        Assert.Null(LockCommands.PreEdit(EditInput("tests/Tools/Fixture.cs", "=> 7;", "=> 8;")));
        Replace("tests/Tools/Fixture.cs", "=> 7;", "=> 8;");
        Assert.Equal(ExitCodes.Ok, LockCommands.Check(_worktree, LockCheckMode.WorkingTree, null, null).ExitCode);

        // The helper in the test project stays locked.
        Assert.NotNull(LockCommands.PreEdit(EditInput("tests/Calc.Tests/Fixture.cs", "=> 5;", "=> 6;")));
        Replace("tests/Calc.Tests/Fixture.cs", "=> 5;", "=> 6;");
        var check = LockCommands.Check(_worktree, LockCheckMode.WorkingTree, null, null);
        Assert.Equal(ExitCodes.Error, check.ExitCode);
        Assert.Contains("tests/Calc.Tests/Fixture.cs::Fixture", check.Message);
    }

    [Theory]
    [Trait("AC", "lock.test-paths")]
    [InlineData("[\"qa/**\"]")]
    [InlineData("[\"QA\"]")]
    public void TestPaths_ReplaceTheDefaultRules(string patterns)
    {
        TestPaths(patterns);
        Cases("calc.add");
        Write("qa/AddChecks.cs", AddTest);
        Write("qa/Fixture.cs", TestFixture);
        Write("tests/Calc.Tests/Calc.Tests.csproj", XunitProject);
        Write("tests/Calc.Tests/Fixture.cs", ToolFixture);

        var target = Target();
        Assert.True(target.ExitCode == ExitCodes.Ok, target.Message);

        var list = LockCommands.List(_worktree, null).Message;
        Assert.Contains("qa/AddChecks.cs::AddTests.Add_ReturnsSum", list);
        Assert.Contains("qa/Fixture.cs::Fixture", list);
        Assert.DoesNotContain("tests/", list);
    }

    [Fact]
    [Trait("AC", "lock.test-paths")]
    public void AnEmptyTestPaths_KeepsTheDefaultRules()
    {
        TestPaths("[]");
        Cases("calc.add");
        Write("qa/AddChecks.cs", AddTest);

        var target = Target();

        Assert.Equal(ExitCodes.Error, target.ExitCode);
        Assert.Contains("calc.add", target.Message);
    }
}
