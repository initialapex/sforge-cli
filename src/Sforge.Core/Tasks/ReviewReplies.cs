using System.Text;
using System.Text.Json;

namespace Sforge.Core.Tasks;

/// <summary>
/// <c>sforge review reply</c>: appends the agent's answer to a comment of the app's spec review
/// (<c>.sforge/review.json</c>, written by sforge-app) to <c>.sforge/review-replies.md</c>, in the format
/// the app's <c>ReviewReplies.Parse</c> reads: a <c>## c&lt;n&gt;</c> heading and the reply text under it.
/// </summary>
public static class ReviewReplies
{
    public const string ReviewFileName = "review.json";
    public const string RepliesFileName = "review-replies.md";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static Outcome Reply(string directory, string commentId, string text)
    {
        var workshop = WorkshopCommands.Find(directory);
        if (workshop is null)
        {
            return WorkshopCommands.NotInWorkshop(directory);
        }

        var sent = SentCommentIds(Path.Combine(workshop.LocalFolder, ReviewFileName));
        if (sent.Count == 0)
        {
            return Outcome.Error("No review was sent in this workshop: .sforge/review.json has no sent comment to reply to.");
        }

        if (!sent.Contains(commentId, StringComparer.Ordinal))
        {
            return Outcome.Error(
                $"'{commentId}' is not a sent comment of the review. Comments that can be answered: {string.Join(", ", sent)}.",
                new { comment = commentId, sent });
        }

        // append-shape: LF line ends, trimmed.
        var reply = text.Replace("\r\n", "\n").Trim();
        if (reply.Length == 0)
        {
            return Outcome.Error("The reply is empty: sforge review reply <comment id> \"<text>\" | -.");
        }

        // reply-text-boundary: a line the app reads as a heading would split this reply.
        if (reply.Split('\n').FirstOrDefault(IsReplyHeading) is { } heading)
        {
            return Outcome.Error(
                $"The reply has the line '{heading}', which the app would read as the heading of another reply. Reword that line.",
                new { comment = commentId, line = heading });
        }

        var path = Path.Combine(workshop.LocalFolder, RepliesFileName);
        var existing = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        var block = new StringBuilder();
        if (existing.Length > 0 && !existing.EndsWith("\n\n", StringComparison.Ordinal))
        {
            block.Append(existing.EndsWith('\n') ? "\n" : "\n\n");
        }

        block.Append("## ").Append(commentId).Append("\n\n").Append(reply).Append('\n');
        File.AppendAllText(path, block.ToString(), Utf8NoBom);

        var file = $"{Workshop.LocalFolderName}/{RepliesFileName}";
        return Outcome.Ok($"Replied to {commentId} in {file}.", new { comment = commentId, file });
    }

    /// <summary>
    /// The ids of the comments whose state is sent; empty when review.json is missing or cannot be read.
    /// Only <c>comments[].id</c> and <c>comments[].state</c> are read (id-check).
    /// </summary>
    private static List<string> SentCommentIds(string reviewPath)
    {
        if (!File.Exists(reviewPath))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(reviewPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("comments", out var comments)
                || comments.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return comments.EnumerateArray()
                .Where(c => c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String
                    && string.Equals(state.GetString(), "sent", StringComparison.OrdinalIgnoreCase)
                    && c.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                .Select(c => c.GetProperty("id").GetString()!)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The app's heading rule: <c>## </c>, then <c>c</c> and ASCII digits once trimmed.</summary>
    private static bool IsReplyHeading(string line)
    {
        if (!line.StartsWith("## ", StringComparison.Ordinal))
        {
            return false;
        }

        var heading = line[3..].Trim();
        return heading.Length > 1 && heading[0] == 'c' && heading[1..].All(char.IsAsciiDigit);
    }
}
