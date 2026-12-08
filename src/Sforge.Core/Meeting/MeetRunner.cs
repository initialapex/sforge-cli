namespace Sforge.Core.Meeting;

/// <summary>How a role's turn ended.</summary>
public enum TurnEnd
{
    Done,
    Blocked,
    Timeout,
    Failed,
}

/// <summary>One wake of one role: the fixed sentence, delivered by a backend.</summary>
public sealed record RoleTurn(
    RoleDefinition Role,
    string WorkshopId,
    string Worktree,
    string ThreadId,
    string Prompt,
    TimeSpan Timeout);

/// <summary>The end of a turn; <paramref name="Cost"/> is the turn's own cost when the backend knows it.</summary>
public sealed record TurnResult(TurnEnd End, string? SessionId = null, decimal? Cost = null, string? Detail = null);

/// <summary>Starts or wakes a role's session and waits for its turn to end (meet-run).</summary>
public interface IRoleBackend
{
    TurnResult RunTurn(RoleTurn turn);
}

public sealed record MeetOptions(TimeSpan TurnTimeout, decimal? MaxCost);

/// <summary>Why <c>meet run</c> stopped.</summary>
public static class StopReasons
{
    public const string Lead = "lead";
    public const string Developer = "developer";
    public const string DecisionRequest = "decision-request";
    public const string Idle = "idle";
    public const string NoProgress = "no-progress";
    public const string MessageLimit = "message-limit";
    public const string Blocked = "blocked";
    public const string Timeout = "timeout";
    public const string Failed = "failed";
    public const string CostLimit = "cost-limit";
}

/// <summary>
/// <c>sforge meet run</c>: calls no model; wakes the role each message names, one at a time, until a stop point.
/// </summary>
public static class MeetRunner
{
    /// <summary>Messages in a row without progress that stop the run (ROLE-16).</summary>
    public const int NoProgressLimit = 6;

    /// <summary>Messages in a thread that stop the run whatever happens (ROLE-16).</summary>
    public const int MessageLimit = 60;

    /// <summary>The sentence that wakes a role; plain text, so no quoting can break a background start.</summary>
    public static string WakeSentence(string threadId) =>
        $"New messages for you in thread {threadId}: run sforge thread read {threadId} --new";

    public static Outcome Run(string cwd, string threadId, IRoleBackend backend, MeetOptions options, Func<string, string?> env) =>
        throw new NotImplementedException();
}
