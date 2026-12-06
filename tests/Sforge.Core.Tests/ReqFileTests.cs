using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

public class ReqFileTests
{
    [Fact]
    public void Skeleton_ParsesBackWithAllFields()
    {
        var id = TaskId.Create(new DateOnly(2026, 12, 6), "device-refresh");
        var text = ReqFile.CreateSkeleton(id, TaskType.Fix, "List does not \"refresh\"", "fix/device-refresh",
            "origin/develop", new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.FromHours(8)));

        var req = ReqFile.Parse(text);

        Assert.Equal("1", req.Get("sforge-req"));
        Assert.Equal("20261206-device-refresh", req.Id);
        Assert.Equal("List does not \"refresh\"", req.Title);
        Assert.Equal("fix", req.Type);
        Assert.Equal(Phases.Spec, req.Phase);
        Assert.Equal("fix/device-refresh", req.Branch);
        Assert.Equal("origin/develop", req.Base);
        Assert.Equal("2026-12-06T01:02:03+08:00", req.Get("created"));
    }

    [Fact]
    public void Skeleton_HasTheFiveSectionsInOrder()
    {
        var text = ReqFile.CreateSkeleton(TaskId.Create(new DateOnly(2026, 1, 1), "x"), TaskType.Feat, "x", "feat/x",
            "develop", DateTimeOffset.UnixEpoch);
        var positions = ReqFile.Sections.Select(s => text.IndexOf($"## {s}\n", StringComparison.Ordinal)).ToList();

        Assert.All(positions, p => Assert.True(p > 0));
        Assert.Equal(positions.OrderBy(p => p), positions);
    }

    [Fact]
    public void Parse_HandlesWindowsLineBreaks()
    {
        var req = ReqFile.Parse("---\r\nid: 20260101-x\r\nphase: verify\r\n---\r\n\r\n## Goal\r\n");
        Assert.Equal("20260101-x", req.Id);
        Assert.Equal("verify", req.Phase);
    }

    [Fact]
    public void Parse_RejectsUnclosedFrontmatter() =>
        Assert.Throws<InvalidDataException>(() => ReqFile.Parse("---\nid: x\n"));
}
