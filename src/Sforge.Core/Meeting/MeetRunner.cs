using System.Text;
using Sforge.Core.Tasks;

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

/// <param name="Sforge">The sforge executable the roles call; null when the caller is not sforge itself (a test host).</param>
public sealed record MeetOptions(TimeSpan TurnTimeout, decimal? MaxCost, string? Sforge = null);

/// <summary>One wake of <c>meet run</c>, as its summary reports it.</summary>
public sealed record Delivery(string Role, IReadOnlyList<string> Messages, string? SessionId, string End, decimal? Cost);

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
/// A message to the lead or the developer stops the run once every role they asked has had its turn (collect-answers).
/// </summary>
public static class MeetRunner
{
    /// <summary>Messages in a row without progress that stop the run (ROLE-16).</summary>
    public const int NoProgressLimit = 6;

    /// <summary>Messages in a thread that stop the run whatever happens (ROLE-16).</summary>
    public const int MessageLimit = 60;

    /// <summary>
    /// The sentence that wakes a role: the read and the post command with <paramref name="sforge"/> as the role types
    /// it (<see cref="CommandOf"/>). Plain text, so no quoting can break a background start, except the quotes of a
    /// path that holds a space.
    /// </summary>
    public static string WakeSentence(string threadId, string sforge = "sforge") =>
        $"New messages for you in thread {threadId}: run {sforge} thread read {threadId} --new, " +
        $"then answer with {sforge} thread post {threadId} --to <participant> --body <text> (options: {sforge} help thread)";

    /// <summary>
    /// How a role types <paramref name="executable"/> in its shell (command-form): forward slashes, which Git Bash
    /// keeps, quoted only when the path holds a space. The headless allow-list names the same text.
    /// </summary>
    public static string CommandOf(string executable)
    {
        var path = executable.Replace('\\', '/');
        return path.Contains(' ') ? $"\"{path}\"" : path;
    }

    /// <summary>Seconds between two looks at a background session's state file.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private const string DeliveredFile = "delivered.txt";

    public static Outcome Run(string cwd, string threadId, IRoleBackend backend, MeetOptions options, Func<string, string?> env)
    {
        var (store, info, error) = ThreadCommands.OpenThread(cwd, threadId);
        if (info is null)
        {
            return error!;
        }

        var caller = Participants.Caller(env);
        if (caller is not (Participants.Lead or Participants.Developer))
        {
            return Outcome.Error($"Only the lead runs a thread; {caller} posts to the lead instead.");
        }

        var (roles, rolesError) = RoleCatalog.Load(store!.Config);
        if (rolesError is not null)
        {
            return rolesError;
        }

        var workshopId = ReqFile.Load(store.Workshop.ReqPath).Id ?? Path.GetFileName(store.Workshop.WorktreePath);
        var sforge = options.Sforge is null ? "sforge" : CommandOf(options.Sforge);
        var delivered = LoadDelivered(store, info.Id);
        var before = store.Messages(info.Id);
        var seenRefs = before.SelectMany(m => m.Refs).ToHashSet(StringComparer.Ordinal);
        var known = before.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var posted = new List<ThreadMessage>();
        var deliveries = new List<Delivery>();
        var notes = new List<string>();
        var quiet = new List<string>();
        var withoutProgress = 0;
        var runCost = 0m;
        var pending = new PendingStop();
        string reason;
        var exitCode = ExitCodes.Ok;

        while (true)
        {
            var messages = store.Messages(info.Id);
            if (messages.Count >= MessageLimit)
            {
                reason = StopReasons.MessageLimit;
                notes.Add($"The thread has {messages.Count} messages (limit {MessageLimit}): decide, split the topic, or close it.");
                break;
            }

            var next = NextDelivery(messages, delivered, askedOnly: pending.Reason is not null);
            if (next is null)
            {
                reason = StopReasons.Idle;
                notes.Add(quiet.Count == 0 ? "Nothing is left to deliver: every role has answered." : "Nothing is left to deliver.");
                break;
            }

            var (roleName, messageIds) = next.Value;
            var role = roles!.FirstOrDefault(r => r.Name == roleName);
            if (role is null)
            {
                reason = StopReasons.Failed;
                exitCode = ExitCodes.Error;
                notes.Add($"{roleName} is not a role any more (sforge role list); its messages stay undelivered.");
                break;
            }

            var result = backend.RunTurn(new RoleTurn(role, workshopId, store.Workshop.WorktreePath, info.Id,
                WakeSentence(info.Id, sforge), options.TurnTimeout));

            var all = store.Messages(info.Id);
            var fresh = all.Where(m => !known.Contains(m.Id)).ToList();
            var answered = fresh.Any(m => m.From == roleName);
            var read = store.ReadIds(info.Id, roleName).Overlaps(messageIds);

            // silent-turn-fails: a role that ended without reading or posting never saw its messages.
            if (result.End == TurnEnd.Done && !answered && !read)
            {
                result = result with
                {
                    End = TurnEnd.Failed,
                    Detail = $"it ended its turn without reading its messages or posting; check that the session can run {sforge}",
                };
            }
            else if (result.End == TurnEnd.Done && !answered && !quiet.Contains(roleName))
            {
                quiet.Add(roleName);
            }

            // A failed start may not have reached the role: its messages wait for the next run.
            if (result.End != TurnEnd.Failed)
            {
                MarkDelivered(store, info.Id, roleName, messageIds, delivered);
            }
            deliveries.Add(new Delivery(roleName, messageIds, result.SessionId, result.End.ToString().ToLowerInvariant(), result.Cost));

            if (result.Cost is { } cost)
            {
                runCost += cost;
                var current = store.LoadInfo(info.Id) ?? info;
                current.Costs[roleName] = current.Costs.GetValueOrDefault(roleName) + cost;
                store.SaveInfo(current);
            }

            known.UnionWith(fresh.Select(m => m.Id));
            posted.AddRange(fresh);

            var reported = false;
            foreach (var message in fresh)
            {
                if (pending.Add(message) is { } note)
                {
                    reported = true;
                    notes.Add(note);
                }
                else
                {
                    withoutProgress = IsProgress(message, seenRefs, all) ? 0 : withoutProgress + 1;
                }

                seenRefs.UnionWith(message.Refs);
            }

            // A failed turn leaves its messages undelivered; when it still reported, its role is not waited for.
            var handled = reported ? delivered.Union(messageIds.Select(id => Key(id, roleName))).ToHashSet(StringComparer.Ordinal) : delivered;
            // A role that ends badly without reporting names the reason itself, also as the last asked role (failure-stop).
            var interrupted = result.End != TurnEnd.Done && !reported;
            var stop = !interrupted && NextDelivery(all, handled, askedOnly: true) is null ? pending.Reason : null;

            if (result.End != TurnEnd.Done)
            {
                if (stop is null)
                {
                    (stop, exitCode) = result.End switch
                    {
                        TurnEnd.Blocked => (StopReasons.Blocked, ExitCodes.Ok),
                        TurnEnd.Timeout => (StopReasons.Timeout, ExitCodes.Ok),
                        _ => (StopReasons.Failed, ExitCodes.Error),
                    };
                }

                // Even when a pending stop gives the reason, the lead must see a role that waits or failed.
                notes.Add(result.End switch
                {
                    TurnEnd.Blocked =>
                        $"{roleName} waits for a permission prompt in session {result.SessionId}: the developer answers it with claude attach {result.SessionId}, then run meet run again.",
                    TurnEnd.Timeout =>
                        $"{roleName} did not finish within {options.TurnTimeout.TotalMinutes:0} minutes (session {result.SessionId}).",
                    _ => $"{roleName} failed{(result.SessionId is null ? string.Empty : $" in session {result.SessionId}")}: {result.Detail}",
                });
            }

            if (stop is null && withoutProgress >= NoProgressLimit)
            {
                stop = StopReasons.NoProgress;
                notes.Add($"{NoProgressLimit} messages in a row brought no proposal, new refs, or answer: steer the roles or decide.");
            }

            if (stop is null && options.MaxCost is { } max && runCost >= max)
            {
                stop = StopReasons.CostLimit;
                notes.Add($"This run cost {runCost:0.00} USD (limit {max:0.00}).");
            }

            if (stop is not null)
            {
                reason = stop;
                break;
            }
        }

        // read-without-answer: not a failure, but the lead should know who stayed silent.
        notes.AddRange(quiet.Select(r => $"{r} read its messages but posted nothing."));
        var text = new StringBuilder($"meet run {info.Id} stopped: {reason}.");
        foreach (var note in notes)
        {
            text.Append('\n').Append(note);
        }

        var woken = deliveries.Count == 0 ? "nobody" : string.Join(", ", deliveries.Select(d => d.Role));
        text.Append("\nWoke: ").Append(woken).Append('.');
        if (posted.Count > 0)
        {
            text.Append("\nNew messages:\n").Append(string.Join("\n", posted.Select(ThreadStore.Format)));
        }

        var costs = (store.LoadInfo(info.Id) ?? info).Costs;
        return new Outcome(exitCode, text.ToString(),
            new { thread = info.Id, stopReason = reason, deliveries, messages = posted, decisionRequest = pending.DecisionRequest, readWithoutAnswer = quiet, runCost, costs });
    }

    /// <summary>
    /// Progress (stop-conditions): a proposal, refs the thread has not seen, or an answer to a question. Messages to
    /// the lead or the developer are not counted: they end the run. Convergence in the req file is not seen here.
    /// </summary>
    private static bool IsProgress(ThreadMessage message, HashSet<string> seenRefs, IReadOnlyList<ThreadMessage> thread)
    {
        if (message.Kind == MessageKinds.Proposal || message.Refs.Any(r => !seenRefs.Contains(r)))
        {
            return true;
        }

        return message.ReplyTo is { } replyTo && thread.Any(m => m.Id == replyTo && m.Kind is MessageKinds.Question or MessageKinds.DecisionRequest);
    }

    /// <summary>
    /// The role of the oldest undelivered message to a role, with every undelivered message to that role. With
    /// <paramref name="askedOnly"/>, only a message of the lead or the developer chooses the role (asked-roles).
    /// </summary>
    private static (string Role, List<string> MessageIds)? NextDelivery(
        IReadOnlyList<ThreadMessage> messages, HashSet<string> delivered, bool askedOnly)
    {
        string? role = null;
        foreach (var message in messages.Where(m => !askedOnly || !IsRole(m.From)))
        {
            role = message.To.FirstOrDefault(r => IsRole(r) && r != message.From && !delivered.Contains(Key(message.Id, r)));
            if (role is not null)
            {
                break;
            }
        }

        if (role is null)
        {
            return null;
        }

        var ids = messages.Where(m => m.To.Contains(role) && m.From != role && !delivered.Contains(Key(m.Id, role))).Select(m => m.Id).ToList();
        return (role, ids);
    }

    private static bool IsRole(string participant) => participant is not (Participants.Lead or Participants.Developer);

    private static string Key(string messageId, string role) => messageId + " " + role;

    private static HashSet<string> LoadDelivered(ThreadStore store, string threadId)
    {
        var path = Path.Combine(store.FolderOf(threadId), DeliveredFile);
        return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal) : [];
    }

    private static void MarkDelivered(ThreadStore store, string threadId, string role, IEnumerable<string> messageIds, HashSet<string> delivered)
    {
        var keys = messageIds.Select(id => Key(id, role)).ToList();
        File.AppendAllLines(Path.Combine(store.FolderOf(threadId), DeliveredFile), keys);
        delivered.UnionWith(keys);
    }

    /// <summary>The messages to the lead or the developer that end the run once every asked role had its turn.</summary>
    private sealed class PendingStop
    {
        /// <summary>The strongest reason first (stop-reason-order).</summary>
        private static readonly string[] Order = [StopReasons.DecisionRequest, StopReasons.Developer, StopReasons.Lead];

        private readonly HashSet<string> _reasons = [];

        public string? Reason => Order.FirstOrDefault(_reasons.Contains);

        /// <summary>The id of the first decision request.</summary>
        public string? DecisionRequest { get; private set; }

        /// <summary>Keeps <paramref name="message"/> and returns its note, or null when it does not end the run.</summary>
        public string? Add(ThreadMessage message)
        {
            if (message.Kind == MessageKinds.DecisionRequest)
            {
                DecisionRequest ??= message.Id;
                _reasons.Add(StopReasons.DecisionRequest);
                return $"{message.From} asks the developer to decide ({message.Id}): relay the question and post their answer.";
            }

            if (message.To.Contains(Participants.Developer))
            {
                _reasons.Add(StopReasons.Developer);
                return $"{message.From} wrote to the developer ({message.Id}).";
            }

            if (message.To.Contains(Participants.Lead))
            {
                _reasons.Add(StopReasons.Lead);
                return $"{message.From} wrote to the lead ({message.Id}).";
            }

            return null;
        }
    }
}
