using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

/// <summary>
/// Background sessions do not report their cost, so a cost limit runs the roles headless (rc1 finding).
/// </summary>
public sealed class MeetBackendChoiceTests
{
    [Fact]
    public void WithoutALimit_TheRolesRunInBackgroundSessions() =>
        Assert.Equal((BackgroundBackend.Key, (string?)null), MeetBackends.Choose(null, maxCost: null));

    [Fact]
    public void ACostLimit_RunsTheRolesHeadless() =>
        Assert.Equal((HeadlessBackend.Key, (string?)null), MeetBackends.Choose(null, maxCost: 1m));

    [Fact]
    public void ACostLimitWithHeadless_IsKept() =>
        Assert.Equal((HeadlessBackend.Key, (string?)null), MeetBackends.Choose("headless", maxCost: 1m));

    [Fact]
    public void ACostLimitWithBackground_IsRefusedWithTheReason()
    {
        var (backend, error) = MeetBackends.Choose("background", maxCost: 1m);

        Assert.Null(backend);
        Assert.Contains("do not report their cost", error);
    }

    [Fact]
    public void AnUnknownBackend_IsRefused() =>
        Assert.Null(MeetBackends.Choose("cloud", maxCost: null).Backend);
}
