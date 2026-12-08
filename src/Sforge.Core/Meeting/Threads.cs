using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sforge.Core.Config;
using Sforge.Core.Repo;
using Sforge.Core.Tasks;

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

/// <summary>
/// The files of the workshop's threads: <c>.sforge/threads/&lt;id&gt;/</c> with <c>thread.json</c> and one
/// <c>&lt;participant&gt;.jsonl</c> per sender. Each sender appends only to its own file; readers merge by time
/// (separate-before-serializing-shared-state), so concurrent posts need no lock.
/// </summary>
public sealed class ThreadStore
{
    public const string FolderName = "threads";
    public const string InfoFile = "thread.json";
    private const string ReadFolder = "read";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions IndentedOptions = new(JsonOptions) { WriteIndented = true };

    public Workshop Workshop { get; }

    public SforgeConfig Config { get; }

    private ThreadStore(Workshop workshop, SforgeConfig config)
    {
        Workshop = workshop;
        Config = config;
    }

    public string Root => Path.Combine(Workshop.LocalFolder, FolderName);

    public string FolderOf(string id) => Path.Combine(Root, id);

    /// <summary>The store of the workshop that contains <paramref name="cwd"/>, or an error outcome.</summary>
    public static (ThreadStore? Store, Outcome? Error) Find(string cwd)
    {
        var location = RepoLocation.Find(cwd);
        if (location is null)
        {
            return (null, Outcome.Error($"{cwd} is not inside a git repository."));
        }

        var workshop = new Workshop(location.WorktreeTop);
        if (!workshop.IsWorkshop)
        {
            return (null, Outcome.Error("Threads live in a workshop: run this inside a task worktree."));
        }

        return (new ThreadStore(workshop, SforgeConfig.Locate(location)), null);
    }

    public ThreadInfo? LoadInfo(string id)
    {
        var path = Path.Combine(FolderOf(id), InfoFile);
        return IsSafeId(id) && File.Exists(path) ? JsonSerializer.Deserialize<ThreadInfo>(File.ReadAllText(path), JsonOptions) : null;
    }

    public void SaveInfo(ThreadInfo info)
    {
        var folder = FolderOf(info.Id);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, InfoFile);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(info, IndentedOptions) + "\n");
        File.Move(temp, path, overwrite: true);
    }

    public IReadOnlyList<ThreadInfo> LoadAll() =>
        Directory.Exists(Root)
            ? Directory.EnumerateDirectories(Root).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)
                .Select(LoadInfo).OfType<ThreadInfo>().ToList()
            : [];

    /// <summary>Every message of the thread, merged from all senders, in time order.</summary>
    public IReadOnlyList<ThreadMessage> Messages(string id)
    {
        var folder = FolderOf(id);
        if (!Directory.Exists(folder))
        {
            return [];
        }

        var messages = new List<ThreadMessage>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.jsonl"))
        {
            foreach (var line in File.ReadAllLines(file))
            {
                if (line.Length > 0 && JsonSerializer.Deserialize<ThreadMessage>(line, JsonOptions) is { } message)
                {
                    messages.Add(message);
                }
            }
        }

        return messages.OrderBy(m => m.At).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
    }

    public void Append(string id, ThreadMessage message) =>
        File.AppendAllText(Path.Combine(FolderOf(id), message.From + ".jsonl"),
            JsonSerializer.Serialize(message, JsonOptions) + "\n", new UTF8Encoding(false));

    public HashSet<string> ReadIds(string id, string participant)
    {
        var path = Path.Combine(FolderOf(id), ReadFolder, participant + ".txt");
        return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal) : [];
    }

    public void MarkRead(string id, string participant, IEnumerable<string> messageIds)
    {
        var folder = Path.Combine(FolderOf(id), ReadFolder);
        Directory.CreateDirectory(folder);
        File.AppendAllLines(Path.Combine(folder, participant + ".txt"), messageIds);
    }

    /// <summary>Thread ids name folders: letters, digits, and dashes only.</summary>
    public static bool IsSafeId(string id) => id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public static string Format(ThreadMessage m)
    {
        var head = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"[{m.At:yyyy-MM-dd HH:mm}] {m.From} -> {string.Join(", ", m.To)} · {m.Kind}");
        if (m.Refs.Count > 0)
        {
            head.Append(" · refs: ").Append(string.Join(", ", m.Refs));
        }

        if (m.ReplyTo is not null)
        {
            head.Append(" · re: ").Append(m.ReplyTo);
        }

        if (m.RelayedFrom is not null)
        {
            head.Append(" · relayed from ").Append(m.RelayedFrom);
        }

        head.Append(" · id ").Append(m.Id);
        var body = string.Join("\n", m.Body.Replace("\r\n", "\n").Split('\n').Select(l => "  " + l));
        return head + "\n" + body;
    }
}

/// <summary><c>sforge thread open | invite | post | read | close | list</c>.</summary>
public static class ThreadCommands
{
    private const int MaxSlugLength = 40;

    public static Outcome Open(string cwd, ThreadOpenInput input, Func<string, string?> env, DateTimeOffset now)
    {
        var (store, error) = ThreadStore.Find(cwd);
        if (store is null)
        {
            return error!;
        }

        var caller = Participants.Caller(env);
        if (caller is not (Participants.Lead or Participants.Developer))
        {
            return Outcome.Error($"Only the lead or the developer opens a thread; {caller} asks the lead in its thread instead.");
        }

        if (string.IsNullOrWhiteSpace(input.Topic))
        {
            return new Outcome(ExitCodes.Usage, "thread open needs --topic \"<what the thread decides>\".");
        }

        var slug = Slug(input.Slug ?? input.Topic);
        if (slug.Length == 0)
        {
            return new Outcome(ExitCodes.Usage,
                "The topic gives no slug (letters a-z and digits): add --slug <short-name>, for example --slug settings-layout.");
        }

        var (roles, rolesError) = RoleCatalog.Load(store.Config);
        if (rolesError is not null)
        {
            return rolesError;
        }

        var invited = input.With.Where(r => r.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (CheckInvites(store, roles!, invited, input.Confirmed) is { } refused)
        {
            return refused;
        }

        var id = $"{now:yyyyMMdd-HHmm}-{slug}";
        for (var n = 2; Directory.Exists(store.FolderOf(id)); n++)
        {
            id = $"{now:yyyyMMdd-HHmm}-{slug}-{n}";
        }

        var info = new ThreadInfo
        {
            Id = id,
            Topic = input.Topic.Trim(),
            Participants = [Participants.Lead, Participants.Developer, .. invited],
            Created = now,
        };
        store.SaveInfo(info);
        return Outcome.Ok($"Opened thread {id}: {info.Topic} (participants: {string.Join(", ", info.Participants)}).",
            new { id, path = store.FolderOf(id), participants = info.Participants });
    }

    public static Outcome Invite(string cwd, string threadId, string role, bool confirmed, Func<string, string?> env)
    {
        var (store, info, error) = OpenThread(cwd, threadId);
        if (info is null)
        {
            return error!;
        }

        var caller = Participants.Caller(env);
        if (caller is not (Participants.Lead or Participants.Developer))
        {
            return Outcome.Error($"Only the lead or the developer invites a role; {caller} asks the lead.");
        }

        var (roles, rolesError) = RoleCatalog.Load(store!.Config);
        if (rolesError is not null)
        {
            return rolesError;
        }

        if (CheckInvites(store, roles!, [role], confirmed) is { } refused)
        {
            return refused;
        }

        if (!info.Participants.Contains(role))
        {
            info.Participants.Add(role);
            store.SaveInfo(info);
        }

        return Outcome.Ok($"{role} takes part in thread {info.Id}.", new { id = info.Id, participants = info.Participants });
    }

    public static Outcome Post(string cwd, string threadId, PostInput input, Func<string, string?> env, DateTimeOffset now)
    {
        var (store, info, error) = OpenThread(cwd, threadId);
        if (info is null)
        {
            return error!;
        }

        var caller = Participants.Caller(env);
        if (!info.Participants.Contains(caller))
        {
            return Outcome.Error($"{caller} does not take part in thread {info.Id} (participants: {string.Join(", ", info.Participants)}).");
        }

        if (!MessageKinds.All.Contains(input.Kind))
        {
            return new Outcome(ExitCodes.Usage, $"Unknown kind '{input.Kind}': use {string.Join(", ", MessageKinds.All)}.");
        }

        if (string.IsNullOrWhiteSpace(input.Body))
        {
            return new Outcome(ExitCodes.Usage, "The message is empty.");
        }

        var to = input.To.Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (to.Contains("all"))
        {
            to = info.Participants.Where(p => p != caller).ToList();
        }

        if (to.Count == 0)
        {
            return new Outcome(ExitCodes.Usage, "thread post needs --to <participant[,participant]> or --to all.");
        }

        var strangers = to.Where(t => !info.Participants.Contains(t)).ToList();
        if (strangers.Count > 0)
        {
            return Outcome.Error($"{string.Join(", ", strangers)} does not take part in thread {info.Id}; invite first (sforge thread invite).");
        }

        if (input.RelayedFrom is not null && (input.RelayedFrom != Participants.Developer || caller != Participants.Lead))
        {
            return Outcome.Error("Only the lead relays, and only the developer's words (--relayed-from developer).");
        }

        var messages = store!.Messages(info.Id);
        if (input.ReplyTo is not null)
        {
            var target = messages.FirstOrDefault(m => m.Id == input.ReplyTo);
            if (target is null)
            {
                return Outcome.Error($"No message {input.ReplyTo} in thread {info.Id}.");
            }

            var byDeveloper = caller == Participants.Developer || input.RelayedFrom == Participants.Developer;
            if (target.Kind == MessageKinds.DecisionRequest && input.Kind == MessageKinds.Answer && !byDeveloper)
            {
                return Outcome.Error(
                    "Only the developer answers a decision-request: the lead relays their words with --relayed-from developer.");
            }
        }

        var message = new ThreadMessage(NewId(now), now, caller, to, input.Kind, input.ReplyTo, input.Body.Trim(),
            input.Refs.Where(r => r.Length > 0).ToList(), input.RelayedFrom);
        store.Append(info.Id, message);
        return Outcome.Ok($"Posted {message.Id} to thread {info.Id}.", new { thread = info.Id, message });
    }

    public static Outcome Read(string cwd, string threadId, bool newOnly, Func<string, string?> env)
    {
        var (store, error) = ThreadStore.Find(cwd);
        if (store is null)
        {
            return error!;
        }

        var info = store.LoadInfo(threadId);
        if (info is null)
        {
            return Outcome.Error($"No thread '{threadId}'. Run sforge thread list.");
        }

        var messages = store.Messages(info.Id);
        if (newOnly)
        {
            var reader = Participants.Caller(env);
            var seen = store.ReadIds(info.Id, reader);
            messages = messages.Where(m => m.From != reader && m.To.Contains(reader) && !seen.Contains(m.Id)).ToList();
            store.MarkRead(info.Id, reader, messages.Select(m => m.Id));
        }

        var header = $"Thread {info.Id}: {info.Topic} ({info.State})";
        var text = messages.Count == 0
            ? header + "\n" + (newOnly ? "No new messages." : "No messages yet.")
            : header + "\n" + string.Join("\n", messages.Select(ThreadStore.Format));
        return Outcome.Ok(text, new { id = info.Id, topic = info.Topic, state = info.State, messages });
    }

    public static Outcome Close(string cwd, string threadId, string outcome, Func<string, string?> env, DateTimeOffset now)
    {
        var (store, info, error) = OpenThread(cwd, threadId);
        if (info is null)
        {
            return error!;
        }

        var caller = Participants.Caller(env);
        if (caller is not (Participants.Lead or Participants.Developer))
        {
            return Outcome.Error($"Only the lead closes a thread; {caller} posts its view to the lead instead.");
        }

        if (string.IsNullOrWhiteSpace(outcome))
        {
            return new Outcome(ExitCodes.Usage, "thread close needs --outcome \"<what was decided>\".");
        }

        info.State = "closed";
        info.Outcome = outcome.Trim();
        info.Closed = now;
        store!.SaveInfo(info);
        return Outcome.Ok($"Closed thread {info.Id}: {info.Outcome}", new { id = info.Id, outcome = info.Outcome });
    }

    public static Outcome List(string cwd)
    {
        var (store, error) = ThreadStore.Find(cwd);
        if (store is null)
        {
            return error!;
        }

        var threads = store.LoadAll().Select(t => new
        {
            id = t.Id,
            topic = t.Topic,
            state = t.State,
            participants = t.Participants,
            messages = store.Messages(t.Id).Count,
            outcome = t.Outcome,
        }).ToList();
        var text = threads.Count == 0
            ? "No threads in this workshop."
            : string.Join("\n", threads.Select(t => $"{t.id}  {t.state,-6} {t.messages,3} msg  {string.Join(",", t.participants)}  {t.topic}"));
        return Outcome.Ok(text, new { threads });
    }

    /// <summary>An open thread of the workshop at <paramref name="cwd"/>, or an error outcome.</summary>
    internal static (ThreadStore? Store, ThreadInfo? Info, Outcome? Error) OpenThread(string cwd, string threadId)
    {
        var (store, error) = ThreadStore.Find(cwd);
        if (store is null)
        {
            return (null, null, error);
        }

        var info = store.LoadInfo(threadId);
        if (info is null)
        {
            return (store, null, Outcome.Error($"No thread '{threadId}'. Run sforge thread list."));
        }

        return info.State == "open"
            ? (store, info, null)
            : (store, null, Outcome.Error($"Thread {info.Id} is closed: {info.Outcome}"));
    }

    /// <summary>
    /// The invite rule (invite-rule): unknown roles are an error; a role outside <c>inviteWithoutAsking</c> (or, without
    /// that list, outside the current phase) needs the developer's yes.
    /// </summary>
    private static Outcome? CheckInvites(ThreadStore store, IReadOnlyList<RoleDefinition> roles, IReadOnlyList<string> invited, bool confirmed)
    {
        var known = roles.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var unknown = invited.Where(r => !known.Contains(r)).ToList();
        if (unknown.Count > 0)
        {
            return Outcome.Error($"Unknown role {string.Join(", ", unknown)}; the roles are {string.Join(", ", known)} (sforge role list).");
        }

        if (confirmed)
        {
            return null;
        }

        var phase = ReqFile.Load(store.Workshop.ReqPath).Phase ?? string.Empty;
        var list = store.Config.Roles?.InviteWithoutAsking;
        var needYes = invited.Where(name =>
            list is not null ? !list.Contains(name) : !roles.First(r => r.Name == name).Phases.Contains(phase)).ToList();
        if (needYes.Count == 0)
        {
            return null;
        }

        var why = list is not null ? "not in roles.inviteWithoutAsking" : $"not a role of the {phase} phase";
        return Outcome.NeedsConfirmation(
            $"Inviting {string.Join(", ", needYes)} ({why}) costs a session: ask the developer, then run again with --yes.",
            new { needsConfirmation = needYes });
    }

    private static string Slug(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length > MaxSlugLength ? slug[..MaxSlugLength].TrimEnd('-') : slug;
    }

    private static string NewId(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
}
