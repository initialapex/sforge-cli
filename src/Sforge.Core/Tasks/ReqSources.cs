using System.Text.Json;
using System.Text.RegularExpressions;
using Sforge.Core.Meeting;

namespace Sforge.Core.Tasks;

/// <summary>
/// The <c>source:</c> field of an Open or Decisions entry: <c>&lt;thread id&gt;#&lt;message id&gt;</c>, the meeting-room
/// message the entry came from. <see cref="Thread"/> and <see cref="Message"/> are null when the text is not of that
/// form; <see cref="Problem"/> is null when the source is well formed and the message exists.
/// </summary>
public sealed record ReqSource(string Text, string? Thread, string? Message, string? Problem);

/// <summary>
/// The message ids of a thread of the workshop, or null when the thread does not exist.
/// </summary>
public delegate IReadOnlySet<string>? ThreadMessageLookup(string threadId);

/// <summary>Parses and checks <c>source:</c> values (APP-25).</summary>
public static partial class ReqSources
{
    public const string Field = "source";

    /// <summary>The form, as problems name it.</summary>
    public const string Form = "<thread id>#<message id>";

    /// <summary>
    /// A thread id as <c>sforge thread open</c> makes it (<c>yyyyMMdd-HHmm-slug</c>, a <c>-n</c> suffix when taken),
    /// then a message id as <c>sforge thread post</c> makes it (<c>yyyyMMddHHmmssfff-xxxxxx</c>).
    /// </summary>
    [GeneratedRegex(@"^(\d{8}-\d{4}-[a-z0-9]+(?:-[a-z0-9]+)*)#(\d{17}-[0-9a-f]{6})$")]
    private static partial Regex SourcePattern();

    /// <summary>The sections whose entries may carry a source.</summary>
    public static IReadOnlyList<string> Sections { get; } = ["Decisions", "Open"];

    /// <summary>Parses <paramref name="text"/> and checks it against the workshop's threads.</summary>
    public static ReqSource Resolve(string text, ThreadMessageLookup threads)
    {
        var value = text.Trim();
        var match = SourcePattern().Match(value);
        if (!match.Success)
        {
            return new ReqSource(value, null, null,
                $"'{value}' is not {Form}, such as 20261209-1030-settings-layout#20261209023015123-a1b2c3.");
        }

        var thread = match.Groups[1].Value;
        var message = match.Groups[2].Value;
        var problem = threads(thread) switch
        {
            null => $"the thread '{thread}' does not exist in .sforge/threads.",
            var ids when !ids.Contains(message) => $"the message '{message}' is not in the thread '{thread}'.",
            _ => null,
        };
        return new ReqSource(value, thread, message, problem);
    }

    /// <summary>The source of <paramref name="entry"/>, or null when it has none.</summary>
    public static ReqSource? Of(ReqEntry entry, ThreadMessageLookup threads) =>
        entry.Field(Field) is { } text ? Resolve(text, threads) : null;

    /// <summary>
    /// The lookup over the threads of <paramref name="workshop"/>; each thread is read once. A thread exists when its
    /// folder holds thread.json. A line that cannot be read, such as one a sender is still appending, is skipped, so
    /// a source problem never becomes a crash of check spec or req show.
    /// </summary>
    public static ThreadMessageLookup For(Workshop workshop)
    {
        var root = Path.Combine(workshop.LocalFolder, ThreadStore.FolderName);
        var cache = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.Ordinal);
        return thread =>
        {
            if (!cache.TryGetValue(thread, out var ids))
            {
                var folder = Path.Combine(root, thread);
                ids = ThreadStore.IsSafeId(thread) && File.Exists(Path.Combine(folder, ThreadStore.InfoFile)) ? MessageIds(folder) : null;
                cache[thread] = ids;
            }

            return ids;
        };
    }

    private static HashSet<string> MessageIds(string folder)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "*.jsonl"))
        {
            foreach (var line in File.ReadLines(file).Where(l => l.Trim().Length > 0))
            {
                try
                {
                    using var message = JsonDocument.Parse(line);
                    if (message.RootElement.ValueKind == JsonValueKind.Object
                        && message.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        ids.Add(id.GetString()!);
                    }
                }
                catch (JsonException)
                {
                    // Skipped: see For.
                }
            }
        }

        return ids;
    }

    /// <summary>A lookup for a req file outside any workshop: no thread exists.</summary>
    public static ThreadMessageLookup None { get; } = _ => null;
}
