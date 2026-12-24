namespace Gheychi.Core.Services;

/// <summary>The ready messages offered above a held message, one per line in a single stored string.</summary>
public static class QuickReplies
{
    public const int MaxCount = 20;
    public const int MaxLength = 160;

    /// <summary>The text on one line, without the spaces around it; empty when there is nothing in it.</summary>
    public static string Normalize(string? text)
    {
        var line = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= MaxLength)
            return line;

        // Never through the middle of an emoji.
        var end = char.IsHighSurrogate(line[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return line[..end].TrimEnd();
    }

    public static string Serialize(IEnumerable<string> replies) => string.Join('\n', Clean(replies));

    /// <summary>The stored list, without blanks, repeats and what is past <see cref="MaxCount"/>.</summary>
    public static string[] Parse(string? stored) => [.. Clean((stored ?? string.Empty).Split('\n'))];

    /// <summary>What the message box holds after a reply is picked: text already typed is kept in front of it.</summary>
    public static string AddTo(string? draft, string reply) =>
        string.IsNullOrWhiteSpace(draft) ? reply : draft.TrimEnd() + " " + reply;

    private static IEnumerable<string> Clean(IEnumerable<string> replies) =>
        replies.Select(Normalize).Where(reply => reply.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxCount);
}
