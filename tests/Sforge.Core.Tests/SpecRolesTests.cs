using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

public class SpecRolesTests
{
    private static readonly string[] Reviewers = ["art-design", "software-architect-designer", "normal-user", "pro-user"];

    [Fact]
    [Trait("AC", "meeting.spec-roles")]
    public void RoleList_HasTheReadOnlyRolesOfTheSpecPhase()
    {
        using var w = new MeetingWorkshop();

        var roles = RolesOf(w);

        foreach (var name in Reviewers)
        {
            Assert.Contains(name, roles.Keys);
            Assert.Equal("sforge:" + name, roles[name]["agent"]!.GetValue<string>());
            Assert.Equal("read", roles[name]["access"]!.GetValue<string>());
            Assert.Equal(["spec"], roles[name]["phases"]!.AsArray().Select(p => p!.GetValue<string>()));
            Assert.Null(roles[name]["model"]);
        }

        w.SetRoles("""{ "definitions": { "pro-user": { "model": "sonnet" } } }""");
        var changed = RolesOf(w)["pro-user"];
        Assert.Equal("sonnet", changed["model"]!.GetValue<string>());
        Assert.Equal("sforge:pro-user", changed["agent"]!.GetValue<string>());
        Assert.Equal("read", changed["access"]!.GetValue<string>());
        Assert.Equal(["spec"], changed["phases"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    [Fact]
    [Trait("AC", "meeting.spec-invite")]
    public void Invite_AsksForNoRoleOfTheSpecPhase()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux");

        foreach (var name in Reviewers.Append("implementer"))
        {
            var invited = ThreadCommands.Invite(w.Worktree, id, name, false, MeetingWorkshop.Lead);
            Assert.True(invited.ExitCode == ExitCodes.Ok, $"{name}: {invited.Message}");
        }

        Assert.Equal(ExitCodes.NeedsConfirmation, ThreadCommands.Invite(w.Worktree, id, "verifier", false, MeetingWorkshop.Lead).ExitCode);

        w.SetPhase("implement");
        var later = ThreadCommands.Open(w.Worktree,
            new ThreadOpenInput("Late review", "late-review", ["pro-user"], false), MeetingWorkshop.Lead, MeetingWorkshop.Now.AddHours(1));
        Assert.Equal(ExitCodes.NeedsConfirmation, later.ExitCode);
    }

    [Fact]
    [Trait("AC", "meeting.role-list-columns")]
    public void RoleList_StartsEachColumnAtOnePlace()
    {
        using var w = new MeetingWorkshop();
        w.SetRoles("""
            { "definitions": { "usb-firmware-protocol-and-timing-reviewer":
                { "agent": "usb-firmware-protocol-and-timing-reviewer", "model": "a-model-with-a-long-name", "phases": ["spec"] } } }
            """);

        var lines = RoleCommands.List(w.Worktree).Message.Split('\n');

        var rows = lines.Select(l => Regex.Match(l.TrimEnd(), @"^(\S+) +(\S+) +(\S+) +(\S+) +(\S+)$")).ToList();
        Assert.All(rows, r => Assert.True(r.Success));
        for (var column = 2; column <= 5; column++)
        {
            Assert.Single(rows.Select(r => r.Groups[column].Index).Distinct());
        }
    }

    private static Dictionary<string, JsonNode> RolesOf(MeetingWorkshop w) =>
        MeetingWorkshop.DataOf(RoleCommands.List(w.Worktree))["roles"]!.AsArray().ToDictionary(r => r!["name"]!.GetValue<string>(), r => r!);
}
