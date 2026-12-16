using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class TaskIdTests
{
    [Theory]
    [InlineData("device-refresh")]
    [InlineData("export2csv")]
    [InlineData("a")]
    public void ValidNames_AreAccepted(string name) => Assert.Null(TaskId.ValidateName(name));

    [Theory]
    [InlineData("")]
    [InlineData("Device-Refresh")]
    [InlineData("device--refresh")]
    [InlineData("-device")]
    [InlineData("device_refresh")]
    [InlineData("裝置")]
    public void InvalidNames_AreRejected(string name) => Assert.NotNull(TaskId.ValidateName(name));

    [Fact]
    public void Value_CombinesDateAndName()
    {
        var id = TaskId.Create(new DateOnly(2026, 12, 6), "device-refresh");
        Assert.Equal("20261206-device-refresh", id.Value);
    }

    [Fact]
    public void TryParse_ReadsBackTheValue()
    {
        Assert.True(TaskId.TryParse("20261206-device-refresh", out var id));
        Assert.Equal(new DateOnly(2026, 12, 6), id!.Date);
        Assert.Equal("device-refresh", id.Name);
        Assert.False(TaskId.TryParse("2026-device", out _));
        Assert.False(TaskId.TryParse("20261399-device", out _));
    }

    [Fact]
    public void TaskTypes_AreTheAgreedTypes()
    {
        Assert.Equal("feat, fix, refactor, perf, docs, hotfix, chore, study", TaskTypes.Keys);
        Assert.True(TaskTypes.TryParse("FIX", out var type));
        Assert.Equal(TaskType.Fix, type);
        Assert.False(TaskTypes.TryParse("test", out _));
    }
}
