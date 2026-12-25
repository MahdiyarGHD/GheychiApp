using System.Text;

namespace Gheychi.Core.Mms;

public enum OutgoingKind
{
    Sms,
    Mms
}

/// <summary>One message to store and hand over.</summary>
/// <param name="Text">Null when it has none.</param>
/// <param name="Items">Indexes into the attachments. For an SMS, the one contact card that is its text.</param>
/// <param name="PhotoBudget">Bytes each photo of it may take.</param>
public sealed record OutgoingMessage(OutgoingKind Kind, string? Text, IReadOnlyList<int> Items, int PhotoBudget);

public enum OutgoingRefusal
{
    None,
    MmsOff,

    /// <summary><see cref="OutgoingPlanResult.Item"/> says which; -1 is the text.</summary>
    ItemTooBig,
    TooManyPeople
}

/// <param name="Messages">In the order they go out; empty when refused, or when there is nothing to send.</param>
public sealed record OutgoingPlanResult(IReadOnlyList<OutgoingMessage> Messages, OutgoingRefusal Refusal = OutgoingRefusal.None, int Item = -1);

/// <summary>Decides what goes out as SMS, what as MMS, and in how many messages.</summary>
public static class OutgoingPlan
{
    // Every message lists everyone it goes to: a number with its "/TYPE=PLMN" and header.
    private const int AddressBytes = 32;

    /// <summary>
    /// Text only to one person: one SMS. Contacts only, to one person: the text as its own SMS, then one SMS per card.
    /// Anything else, and everything to a group: MMS, split by <see cref="MmsFit"/>, the text with the first.
    /// </summary>
    /// <param name="bytes">For each item what <see cref="MmsFitItem.Bytes"/> asks for.</param>
    public static OutgoingPlanResult Build(
        string? text,
        IReadOnlyList<AttachmentItem> items,
        IReadOnlyList<long> bytes,
        MmsLimits limits,
        int recipients)
    {
        if (string.IsNullOrWhiteSpace(text))
            text = null;

        if (text is null && items.Count == 0)
            return new OutgoingPlanResult([]);

        if (recipients <= 1 && items.All(i => i.Kind == MmsAttachmentKind.Contact))
        {
            var messages = items.Select((_, i) => new OutgoingMessage(OutgoingKind.Sms, null, [i], 0)).ToList();
            if (text is not null)
                messages.Insert(0, new OutgoingMessage(OutgoingKind.Sms, text, [], 0));
            return new OutgoingPlanResult(messages);
        }

        if (!limits.Enabled)
            return new OutgoingPlanResult([], OutgoingRefusal.MmsOff);
        if (recipients > limits.MaxRecipients)
            return new OutgoingPlanResult([], OutgoingRefusal.TooManyPeople);

        // An item's name is in its headers twice, and a long one in Persian takes more than MmsFit sets aside for an item.
        // shortcut: every message gives up the bytes of all names, count them per message if names ever get long enough to matter.
        var nameBytes = items.Sum(i => 2 * Encoding.UTF8.GetByteCount(i.Name));
        var messageBytes = limits.MaxMessageBytes - recipients * AddressBytes - nameBytes;
        var textBytes = text is null ? 0 : Encoding.UTF8.GetByteCount(text);
        if (textBytes > messageBytes - MmsFit.MessageOverheadBytes || (limits.MaxTextBytes > 0 && textBytes > limits.MaxTextBytes))
            return new OutgoingPlanResult([], OutgoingRefusal.ItemTooBig);

        var fit = MmsFit.Plan(items.Select((item, i) => new MmsFitItem(bytes[i], CanShrink(item))).ToList(), textBytes, messageBytes);
        if (fit.TooBigItem >= 0)
            return new OutgoingPlanResult([], OutgoingRefusal.ItemTooBig, fit.TooBigItem);

        return new OutgoingPlanResult(fit.Messages
            .Select((m, i) => new OutgoingMessage(OutgoingKind.Mms, i == 0 ? text : null, m.Items, m.PhotoBudget))
            .ToList());
    }

    /// <summary>A GIF made smaller would stop moving, so it takes its size like a file.</summary>
    public static bool CanShrink(AttachmentItem item) =>
        item.Kind == MmsAttachmentKind.Photo && !item.ContentType.StartsWith("image/gif", StringComparison.OrdinalIgnoreCase);
}
