using System.Text.RegularExpressions;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tests;

public class MeetingThreadTests
{
    private static readonly DateTimeOffset T0 = MeetingWorkshop.Now;

    [Fact]
    [Trait("AC", "meeting.thread-open")]
    public void Open_CreatesTheThreadWithLeadDeveloperAndInvitedRoles()
    {
        using var w = new MeetingWorkshop();

        var outcome = ThreadCommands.Open(w.Worktree,
            new ThreadOpenInput("Settings layout", "settings-layout", ["ui-ux"], false), MeetingWorkshop.Lead, T0);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var id = MeetingWorkshop.ThreadIdOf(outcome);
        Assert.Matches(new Regex(@"^\d{8}-\d{4}-settings-layout$"), id);
        Assert.Contains(id, outcome.Message);
        var thread = w.ThreadJson(id);
        Assert.Equal("Settings layout", thread["topic"]!.GetValue<string>());
        Assert.Equal("open", thread["state"]!.GetValue<string>());
        var participants = thread["participants"]!.AsArray().Select(p => p!.GetValue<string>()).ToList();
        Assert.Equal(["lead", "developer", "ui-ux"], participants);
    }

    [Fact]
    [Trait("AC", "meeting.thread-open")]
    public void Open_NeedsASlugWhenTheTopicGivesNone()
    {
        using var w = new MeetingWorkshop();

        var outcome = ThreadCommands.Open(w.Worktree,
            new ThreadOpenInput("設定頁版面", null, ["ui-ux"], false), MeetingWorkshop.Lead, T0);

        Assert.Equal(ExitCodes.Usage, outcome.ExitCode);
        Assert.False(Directory.Exists(Path.Combine(w.Worktree, ".sforge", "threads"))
                     && Directory.EnumerateDirectories(Path.Combine(w.Worktree, ".sforge", "threads")).Any());
    }

    [Fact]
    [Trait("AC", "meeting.invite-rule")]
    public void Open_AsksBeforeInvitingARoleOfAnotherPhase()
    {
        using var w = new MeetingWorkshop();

        var asked = ThreadCommands.Open(w.Worktree,
            new ThreadOpenInput("Settings layout", "settings-layout", ["verifier"], false), MeetingWorkshop.Lead, T0);

        Assert.Equal(ExitCodes.NeedsConfirmation, asked.ExitCode);
        Assert.Contains("verifier", asked.Message);
        Assert.Contains("developer", asked.Message);
        var threads = Path.Combine(w.Worktree, ".sforge", "threads");
        Assert.False(Directory.Exists(threads) && Directory.EnumerateDirectories(threads).Any());

        var confirmed = ThreadCommands.Open(w.Worktree,
            new ThreadOpenInput("Settings layout", "settings-layout", ["verifier"], true), MeetingWorkshop.Lead, T0);

        Assert.Equal(ExitCodes.Ok, confirmed.ExitCode);
        var id = MeetingWorkshop.ThreadIdOf(confirmed);
        Assert.Contains("verifier", w.ThreadJson(id)["participants"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    [Fact]
    [Trait("AC", "meeting.invite-rule")]
    public void Open_InvitesListedRolesWithoutAsking()
    {
        using var w = new MeetingWorkshop();
        w.SetRoles("""{ "inviteWithoutAsking": ["verifier"] }""");

        var outcome = ThreadCommands.Open(w.Worktree,
            new ThreadOpenInput("Settings layout", "settings-layout", ["verifier"], false), MeetingWorkshop.Lead, T0);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
    }

    [Fact]
    [Trait("AC", "meeting.invite-rule")]
    public void Invite_FollowsTheSameRuleAndRejectsUnknownRoles()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux");

        var asked = ThreadCommands.Invite(w.Worktree, id, "implementer", false, MeetingWorkshop.Lead);
        Assert.Equal(ExitCodes.NeedsConfirmation, asked.ExitCode);

        var confirmed = ThreadCommands.Invite(w.Worktree, id, "implementer", true, MeetingWorkshop.Lead);
        Assert.Equal(ExitCodes.Ok, confirmed.ExitCode);
        Assert.Contains("implementer", w.ThreadJson(id)["participants"]!.AsArray().Select(p => p!.GetValue<string>()));

        var unknown = ThreadCommands.Open(w.Worktree,
            new ThreadOpenInput("Other", "other", ["nobody"], true), MeetingWorkshop.Lead, T0);
        Assert.Equal(ExitCodes.Error, unknown.ExitCode);
        Assert.Contains("ui-ux", unknown.Message);
        Assert.Contains("verifier", unknown.Message);
    }

    [Fact]
    [Trait("AC", "meeting.post-identity")]
    public void Post_TakesTheSenderFromTheEnvironment()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux", "implementer");

        var role = w.Post(MeetingWorkshop.AsRole("ui-ux"), id, "implementer", "question", "Can the grid sort by drag?", T0.AddMinutes(1));
        var lead = w.Post(MeetingWorkshop.Lead, id, "ui-ux", "message", "Please draft the layout.", T0.AddMinutes(2));
        var developer = w.Post(MeetingWorkshop.Developer, id, "lead", "message", "Buttons on the right.", T0.AddMinutes(3));

        Assert.All([role, lead, developer], o => Assert.Equal(ExitCodes.Ok, o.ExitCode));
        var uiux = Assert.Single(w.Lines(id, "ui-ux"));
        Assert.Equal("ui-ux", uiux["from"]!.GetValue<string>());
        Assert.Equal(["implementer"], uiux["to"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Equal("question", uiux["kind"]!.GetValue<string>());
        Assert.Equal("Can the grid sort by drag?", uiux["body"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(uiux["id"]!.GetValue<string>()));
        Assert.Equal(T0.AddMinutes(1), uiux["at"]!.GetValue<DateTimeOffset>());
        Assert.Equal("lead", Assert.Single(w.Lines(id, "lead"))["from"]!.GetValue<string>());
        Assert.Equal("developer", Assert.Single(w.Lines(id, "developer"))["from"]!.GetValue<string>());
    }

    [Fact]
    [Trait("AC", "meeting.post-identity")]
    public void Post_ToAllAddressesEveryOtherParticipant()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux", "implementer");

        w.Post(MeetingWorkshop.Lead, id, "all", "message", "Kick-off.", T0.AddMinutes(1));

        var to = Assert.Single(w.Lines(id, "lead"))["to"]!.AsArray().Select(t => t!.GetValue<string>()).ToHashSet();
        Assert.Equal(new HashSet<string> { "developer", "ui-ux", "implementer" }, to);
    }

    [Fact]
    [Trait("AC", "meeting.post-identity")]
    public void Post_RejectsNonParticipants()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux", "implementer");

        var toStranger = w.Post(MeetingWorkshop.Lead, id, "verifier", "message", "Hello?", T0.AddMinutes(1));
        var fromStranger = w.Post(MeetingWorkshop.AsRole("verifier"), id, "lead", "message", "Hello?", T0.AddMinutes(2));

        Assert.Equal(ExitCodes.Error, toStranger.ExitCode);
        Assert.Equal(ExitCodes.Error, fromStranger.ExitCode);
        Assert.Empty(w.Lines(id, "lead"));
        Assert.Empty(w.Lines(id, "verifier"));
    }

    [Fact]
    [Trait("AC", "meeting.developer-answer")]
    public void Answer_OnlyTheDeveloperOrTheLeadRelayingThem()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux", "implementer");
        var request = w.Post(MeetingWorkshop.AsRole("ui-ux"), id, "developer", "decision-request", "Multi-select delete?", T0.AddMinutes(1));
        var requestId = MeetingWorkshop.DataOf(request)["message"]!["id"]!.GetValue<string>();

        var byRole = w.Post(MeetingWorkshop.AsRole("implementer"), id, "ui-ux", "answer", "Yes", T0.AddMinutes(2), replyTo: requestId);
        Assert.Equal(ExitCodes.Error, byRole.ExitCode);
        Assert.Contains("developer", byRole.Message);

        var relayed = w.Post(MeetingWorkshop.Lead, id, "ui-ux", "answer", "Yes, support it.", T0.AddMinutes(3), replyTo: requestId, relayedFrom: "developer");
        Assert.Equal(ExitCodes.Ok, relayed.ExitCode);
        var line = Assert.Single(w.Lines(id, "lead"));
        Assert.Equal("lead", line["from"]!.GetValue<string>());
        Assert.Equal("developer", line["relayedFrom"]!.GetValue<string>());

        var leadOwn = w.Post(MeetingWorkshop.Lead, id, "ui-ux", "answer", "Yes", T0.AddMinutes(4), replyTo: requestId);
        Assert.Equal(ExitCodes.Error, leadOwn.ExitCode);

        var developer = w.Post(MeetingWorkshop.Developer, id, "ui-ux", "answer", "Yes", T0.AddMinutes(5), replyTo: requestId);
        Assert.Equal(ExitCodes.Ok, developer.ExitCode);
        Assert.Single(w.Lines(id, "developer"));

        var roleRelay = w.Post(MeetingWorkshop.AsRole("implementer"), id, "ui-ux", "message", "The developer said yes.", T0.AddMinutes(6), relayedFrom: "developer");
        Assert.Equal(ExitCodes.Error, roleRelay.ExitCode);
        Assert.Contains("lead", roleRelay.Message);
    }

    [Fact]
    [Trait("AC", "meeting.read-merge")]
    public void Read_MergesEveryParticipantInTimeOrder()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux", "implementer");
        w.Post(MeetingWorkshop.Lead, id, "ui-ux", "message", "one", T0.AddMinutes(1));
        w.Post(MeetingWorkshop.AsRole("implementer"), id, "ui-ux", "question", "three", T0.AddMinutes(3), refs: "AC-04");
        w.Post(MeetingWorkshop.AsRole("ui-ux"), id, "implementer", "proposal", "two", T0.AddMinutes(2), refs: "mockups/v1.html");
        w.Post(MeetingWorkshop.Lead, id, "all", "message", "four", T0.AddMinutes(4));

        var outcome = ThreadCommands.Read(w.Worktree, id, false, MeetingWorkshop.Lead);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var bodies = MeetingWorkshop.DataOf(outcome)["messages"]!.AsArray().Select(m => m!["body"]!.GetValue<string>()).ToList();
        Assert.Equal(["one", "two", "three", "four"], bodies);
        var lines = outcome.Message.Split('\n');
        Assert.True(Array.FindIndex(lines, l => l.Contains("two")) < Array.FindIndex(lines, l => l.Contains("three")));
        Assert.Contains("mockups/v1.html", outcome.Message);
        Assert.Contains("proposal", outcome.Message);
    }

    [Fact]
    [Trait("AC", "meeting.read-merge")]
    public void ReadNew_ShowsOnlyUnreadMessagesForTheReader()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux", "implementer");
        w.Post(MeetingWorkshop.Lead, id, "ui-ux", "message", "for ui-ux only", T0.AddMinutes(1));
        w.Post(MeetingWorkshop.AsRole("ui-ux"), id, "implementer", "question", "for implementer", T0.AddMinutes(2));
        w.Post(MeetingWorkshop.Lead, id, "all", "message", "for everyone", T0.AddMinutes(3));

        var first = ThreadCommands.Read(w.Worktree, id, true, MeetingWorkshop.AsRole("implementer"));
        var second = ThreadCommands.Read(w.Worktree, id, true, MeetingWorkshop.AsRole("implementer"));

        var bodies = MeetingWorkshop.DataOf(first)["messages"]!.AsArray().Select(m => m!["body"]!.GetValue<string>()).ToList();
        Assert.Equal(["for implementer", "for everyone"], bodies);
        Assert.Empty(MeetingWorkshop.DataOf(second)["messages"]!.AsArray());
    }

    [Fact]
    [Trait("AC", "meeting.close-lead-only")]
    public void Close_OnlyByTheLeadAndThenNoMorePosts()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux");

        var byRole = ThreadCommands.Close(w.Worktree, id, "Use mockup v3", MeetingWorkshop.AsRole("ui-ux"), T0.AddMinutes(5));
        Assert.Equal(ExitCodes.Error, byRole.ExitCode);
        Assert.Equal("open", w.ThreadJson(id)["state"]!.GetValue<string>());

        var byLead = ThreadCommands.Close(w.Worktree, id, "Use mockup v3", MeetingWorkshop.Lead, T0.AddMinutes(6));
        Assert.Equal(ExitCodes.Ok, byLead.ExitCode);
        Assert.Equal("closed", w.ThreadJson(id)["state"]!.GetValue<string>());
        Assert.Equal("Use mockup v3", w.ThreadJson(id)["outcome"]!.GetValue<string>());

        var late = w.Post(MeetingWorkshop.Lead, id, "ui-ux", "message", "One more thing", T0.AddMinutes(7));
        Assert.Equal(ExitCodes.Error, late.ExitCode);
    }

    [Fact]
    [Trait("AC", "meeting.close-lead-only")]
    public void List_ShowsTheWorkshopThreads()
    {
        using var w = new MeetingWorkshop();
        var id = w.OpenThread("ui-ux");
        w.Post(MeetingWorkshop.Lead, id, "ui-ux", "message", "one", T0.AddMinutes(1));
        w.Post(MeetingWorkshop.AsRole("ui-ux"), id, "lead", "message", "two", T0.AddMinutes(2));

        var outcome = ThreadCommands.List(w.Worktree);

        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        var thread = Assert.Single(MeetingWorkshop.DataOf(outcome)["threads"]!.AsArray())!;
        Assert.Equal(id, thread["id"]!.GetValue<string>());
        Assert.Equal("Settings layout", thread["topic"]!.GetValue<string>());
        Assert.Equal("open", thread["state"]!.GetValue<string>());
        Assert.Equal(3, thread["participants"]!.AsArray().Count);
        Assert.Equal(2, thread["messages"]!.GetValue<int>());
    }
}
