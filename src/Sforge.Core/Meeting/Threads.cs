namespace Sforge.Core.Meeting;

/// <summary>Kinds of thread messages (thread-files).</summary>
public static class MessageKinds
{
    public const string Message = "message";
    public const string Question = "question";
    public const string Proposal = "proposal";
    public const string DecisionRequest = "decision-request";
    public const string Answer = "answer";
    public const string Handoff = "handoff";

    public static readonly IReadOnlyList<string> All = [Message, Question, Proposal, DecisionRequest, Answer, Handoff];
}

/// <summary>One message, one line of its sender's <c>&lt;participant&gt;.jsonl</c>.</summary>
public sealed record ThreadMessage(
    string Id,
    DateTimeOffset At,
    string From,
    IReadOnlyList<string> To,
    string Kind,
    string? ReplyTo,
    string Body,
    IReadOnlyList<string> Refs,
    string? RelayedFrom);

/// <summary>The <c>thread.json</c> of a thread.</summary>
public sealed class ThreadInfo
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public string Id { get; set; } = string.Empty;

    public string Topic { get; set; } = string.Empty;

    /// <summary>open or closed.</summary>
    public string State { get; set; } = "open";

    public List<string> Participants { get; set; } = [];

    public string? Outcome { get; set; }

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset? Closed { get; set; }

    /// <summary>Cost in US dollars per role, known only from the headless backend.</summary>
    public Dictionary<string, decimal> Costs { get; set; } = [];
}

public sealed record ThreadOpenInput(string? Topic, string? Slug, IReadOnlyList<string> With, bool Confirmed);

public sealed record PostInput(
    IReadOnlyList<string> To,
    string Kind,
    string? ReplyTo,
    IReadOnlyList<string> Refs,
    string? RelayedFrom,
    string Body);

/// <summary><c>sforge thread open | invite | post | read | close | list</c>.</summary>
public static class ThreadCommands
{
    public static Outcome Open(string cwd, ThreadOpenInput input, Func<string, string?> env, DateTimeOffset now) =>
        throw new NotImplementedException();

    public static Outcome Invite(string cwd, string threadId, string role, bool confirmed, Func<string, string?> env) =>
        throw new NotImplementedException();

    public static Outcome Post(string cwd, string threadId, PostInput input, Func<string, string?> env, DateTimeOffset now) =>
        throw new NotImplementedException();

    public static Outcome Read(string cwd, string threadId, bool newOnly, Func<string, string?> env) =>
        throw new NotImplementedException();

    public static Outcome Close(string cwd, string threadId, string outcome, Func<string, string?> env, DateTimeOffset now) =>
        throw new NotImplementedException();

    public static Outcome List(string cwd) => throw new NotImplementedException();
}
