using System.Text.Json.Serialization;

namespace Gheychi.Core.Scheduling;

/// <summary>
/// A message waiting to go out: one scheduled for a time the user picked, or one held for the send delay so it can
/// still be undone. Kept apart from the SMS store until it is sent, so other apps never see an unsent message.
/// </summary>
/// <param name="Address">The recipient; for a group, all of them separated by <c>;</c>.</param>
/// <param name="Attachments">The private folder of what goes with the text; null for text alone.</param>
/// <param name="IsDelay">True for a message held by the send delay, false for one scheduled for a chosen time.</param>
public sealed record ScheduledMessage(
    string Id,
    long ThreadId,
    string Address,
    string Text,
    int SubId,
    long SendAtMillis,
    bool IsDelay,
    // Left out when there is none, so that a text is saved as it always was.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Attachments = null)
{
    private const char Separator = ';';

    /// <summary>Whether it goes through the outbox for multimedia messages. The path for a text would send only the text, and to nobody.</summary>
    [JsonIgnore]
    public bool IsMultimedia => Attachments is not null || Address.Contains(Separator);

    [JsonIgnore]
    public IReadOnlyList<string> Recipients => Address.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string AddressOf(IEnumerable<string> recipients) => string.Join(Separator, recipients);
}
