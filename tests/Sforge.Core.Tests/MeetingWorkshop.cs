using System.Text.Json.Nodes;
using Sforge.Core.Meeting;
using Sforge.Core.Tasks;

namespace Sforge.Core.Tests;

/// <summary>A throwaway repository set up with sforge and one feat workshop, for the meeting-room tests.</summary>
public sealed class MeetingWorkshop : IDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.FromHours(8));

    public TempRepo Repo { get; }

    public string Worktree { get; }

    public string Id => "20261208-settings";

    public MeetingWorkshop()
    {
        Repo = new TempRepo();
        Repo.SetUpSforge();
        TaskService.Start(new StartOptions(Repo.Root, "feat", "settings", "Settings page", null, Now));
        Worktree = Path.Combine(Repo.Root, ".claude", "worktrees", Id);
    }

    public static Func<string, string?> Env(params (string Name, string Value)[] variables)
    {
        var map = variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return name => map.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>The lead: a session inside Claude Code without a role.</summary>
    public static Func<string, string?> Lead => Env(("CLAUDECODE", "1"));

    /// <summary>The developer in their own shell.</summary>
    public static Func<string, string?> Developer => Env();

    /// <summary>A role session started by meet run.</summary>
    public static Func<string, string?> AsRole(string role) => Env(("CLAUDECODE", "1"), ("SFORGE_ROLE", role));

    /// <summary>Adds <paramref name="roles"/> as the <c>roles</c> object of the worktree's <c>.sforge.json</c>.</summary>
    public void SetRoles(string rolesJson)
    {
        var path = Path.Combine(Worktree, ".sforge.json");
        var config = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        config["roles"] = JsonNode.Parse(rolesJson);
        File.WriteAllText(path, config.ToJsonString());
    }

    public void SetPhase(string phase) => WorkshopCommands.SetPhase(Worktree, phase);

    /// <summary>Opens a thread as the lead and returns its id.</summary>
    public string OpenThread(params string[] with)
    {
        var outcome = ThreadCommands.Open(Worktree, new ThreadOpenInput("Settings layout", "settings-layout", with, true), Lead, Now);
        Assert.Equal(ExitCodes.Ok, outcome.ExitCode);
        return ThreadIdOf(outcome);
    }

    public static string ThreadIdOf(Outcome outcome) => DataOf(outcome)["id"]!.GetValue<string>();

    public static JsonNode DataOf(Outcome outcome) =>
        JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(outcome.Data,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }))!;

    public Outcome Post(Func<string, string?> env, string thread, string to, string kind, string body,
        DateTimeOffset at, string? replyTo = null, string? refs = null, string? relayedFrom = null) =>
        ThreadCommands.Post(Worktree, thread,
            new PostInput(to.Split(','), kind, replyTo, refs is null ? [] : refs.Split(','), relayedFrom, body), env, at);

    public string ThreadFolder(string thread) => Path.Combine(Worktree, ".sforge", "threads", thread);

    public JsonNode ThreadJson(string thread) => JsonNode.Parse(File.ReadAllText(Path.Combine(ThreadFolder(thread), "thread.json")))!;

    public IReadOnlyList<JsonNode> Lines(string thread, string participant)
    {
        var path = Path.Combine(ThreadFolder(thread), participant + ".jsonl");
        return File.Exists(path)
            ? File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!).ToList()
            : [];
    }

    public void Dispose() => Repo.Dispose();
}
