using Sforge.Core.Locking;

namespace Sforge.Core.Tests;

/// <summary>Looking up locked items by key: the same hashes as Locate, without going through tagged tests.</summary>
public sealed class TestLocatorKeyTests
{
    private const string Tests =
        """
        using Xunit;

        public class CalcTests
        {
            [Fact]
            [Trait("AC", "calc.add")]
            public void Add_ReturnsSum() => Assert.Equal(new Fixture().Load("data/add.json").Length, 5);
        }
        """;

    private const string Fixture =
        """
        public class Fixture
        {
            public string Load(string path) => path;
        }

        public class Unused
        {
            public int Value => 1;
        }
        """;

    private const string CTests =
        """
        static void test_calc_add(void)
        {
            check(add(2, 3) == 5);
        }

        static void helper(void)
        {
        }
        """;

    private static readonly Dictionary<string, string?> Files = new(StringComparer.Ordinal)
    {
        ["tests/CalcTests.cs"] = Tests,
        ["tests/Fixture.cs"] = Fixture,
        ["tests/data/add.json"] = "{ \"a\": 2 }\n",
        ["tests/test_calc.c"] = CTests,
    };

    [Fact]
    public void HashesByKey_ReturnsTheHashesLocateComputes()
    {
        var located = TestLocator.Locate(Files, ["calc.add"]);

        var hashes = TestLocator.HashesByKey(Files, located.Select(i => i.Key));

        Assert.Contains(located, i => i.Key == "tests/Fixture.cs::Fixture");
        Assert.Contains(located, i => i.Key == "tests/data/add.json");
        Assert.Contains(located, i => i.Key == "tests/test_calc.c::test_calc_add");
        Assert.Contains(located, i => i.Key == "tests/test_calc.c");
        Assert.Equal(located.ToDictionary(i => i.Key, i => i.Hash), hashes);
    }

    [Fact]
    public void HashesByKey_FindsAHelperThatNoTaggedTestUses()
    {
        var hashes = TestLocator.HashesByKey(Files, ["tests/Fixture.cs::Unused", "tests/Fixture.cs::Unused.Value"]);

        Assert.DoesNotContain(TestLocator.Locate(Files, ["calc.add"]), i => i.Key.Contains("Unused", StringComparison.Ordinal));
        Assert.Equal(2, hashes.Count);
    }

    [Fact]
    public void HashesByKey_LeavesOutAKeyThatIsNotThere()
    {
        var hashes = TestLocator.HashesByKey(Files,
            ["tests/Fixture.cs::Missing", "tests/Gone.cs::Fixture", "tests/data/gone.json", "tests/test_calc.c::missing"]);

        Assert.Empty(hashes);
    }
}
