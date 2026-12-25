namespace Gheychi.Core.Mms;

/// <summary>
/// The phone's own number as received messages tell it, for a SIM that does not hold it. The only recipient of a message is
/// the phone, unless the sender put it in Bcc and somebody else in To: so it takes two people to say the same.
/// </summary>
/// <param name="Number">Believed; null while there is none.</param>
/// <param name="Candidate">What one sender said since then.</param>
/// <param name="Sender">Who that was.</param>
public sealed record LearntNumber(string? Number = null, string? Candidate = null, string? Sender = null)
{
    /// <param name="number">The only recipient of a received message.</param>
    public LearntNumber With(string number, string sender)
    {
        number = MmsConversation.KeyOf(number);
        sender = MmsConversation.KeyOf(sender);
        if (number == Number)
            return new LearntNumber(Number);
        if (number != Candidate)
            return new LearntNumber(Number, number, sender);
        return sender.Equals(Sender, StringComparison.OrdinalIgnoreCase) ? this : new LearntNumber(number);
    }

    public string ToSetting() => $"{Number}|{Candidate}|{Sender}";

    public static LearntNumber FromSetting(string? setting) =>
        setting?.Split('|', 3) is [var number, var candidate, var sender]
            ? new LearntNumber(OrNull(number), OrNull(candidate), OrNull(sender))
            : new LearntNumber();

    private static string? OrNull(string text) => text.Length > 0 ? text : null;
}
