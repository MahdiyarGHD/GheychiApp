namespace Gheychi.Core.Services;

/// <summary>
/// The ready messages offered above a held message, one per line in a single stored string. A line break inside a
/// message is stored as \n, and a backslash as two.
/// </summary>
public static class QuickReplies
{
    public const int MaxCount = 20;
    public const int MaxLength = 160;

    /// <summary>The text without the space around it; empty when there is nothing in it.</summary>
    public static string Normalize(string? text)
    {
        var reply = (text ?? string.Empty).ReplaceLineEndings("\n").Trim();
        if (reply.Length <= MaxLength)
            return reply;

        // Never through the middle of an emoji.
        var end = char.IsHighSurrogate(reply[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return reply[..end].TrimEnd();
    }

    public static string Serialize(IEnumerable<string> replies) =>
        string.Join('\n', Clean(replies).Select(reply => reply.Replace("\\", "\\\\").Replace("\n", "\\n")));

    /// <summary>The stored list, without blanks, repeats and what is past <see cref="MaxCount"/>.</summary>
    public static string[] Parse(string? stored) => [.. Clean((stored ?? string.Empty).Split('\n').Select(Unescape))];

    /// <summary>What the message box holds after a reply is picked: text already typed is kept in front of it.</summary>
    public static string AddTo(string? draft, string reply) =>
        string.IsNullOrWhiteSpace(draft) ? reply : draft.TrimEnd() + " " + reply;

    private static string Unescape(string line) =>
        string.Join('\\', line.Split("\\\\").Select(part => part.Replace("\\n", "\n")));

    private static IEnumerable<string> Clean(IEnumerable<string> replies) =>
        replies.Select(Normalize).Where(reply => reply.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxCount);
}
