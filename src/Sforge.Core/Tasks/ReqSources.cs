namespace Sforge.Core.Tasks;

/// <summary>
/// The <c>source:</c> field of an Open or Decisions entry: <c>&lt;thread id&gt;#&lt;message id&gt;</c>, the meeting-room
/// message the entry came from. <see cref="Problem"/> is null when the source is well formed and the message exists.
/// </summary>
public sealed record ReqSource(string Text, string? Thread, string? Message, string? Problem);

/// <summary>
/// The message ids of a thread of the workshop, or null when the thread does not exist.
/// </summary>
public delegate IReadOnlySet<string>? ThreadMessageLookup(string threadId);

/// <summary>Parses and checks <c>source:</c> values (APP-25).</summary>
public static partial class ReqSources
{
    /// <summary>The sections whose entries may carry a source.</summary>
    public static IReadOnlyList<string> Sections { get; } = ["Decisions", "Open"];

    /// <summary>Parses <paramref name="text"/> and checks it against the workshop's threads.</summary>
    public static ReqSource Resolve(string text, ThreadMessageLookup threads) => throw new NotImplementedException();

    /// <summary>The lookup over the threads of <paramref name="workshop"/>.</summary>
    public static ThreadMessageLookup For(Workshop workshop) => throw new NotImplementedException();

    /// <summary>A lookup for a req file outside any workshop: no thread exists.</summary>
    public static ThreadMessageLookup None { get; } = _ => null;
}
