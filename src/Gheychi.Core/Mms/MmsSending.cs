using System.Globalization;
using System.Text;
using Gheychi.Core.Models;
using Gheychi.Core.Scheduling;
using Gheychi.Core.Services;

namespace Gheychi.Core.Mms;

/// <summary>How far a message has come on its way out, to know after the app was ended in between.</summary>
/// <param name="IsTakenBack">Undone: it goes back to the draft and is not sent.</param>
/// <param name="IsStored">Every message it became is in the phone's store. None is handed over before that.</param>
/// <param name="SmsRows">The rows of those that go as SMS and were not handed over yet: unlike an MMS row, nothing in them says so.</param>
public sealed record MmsSendJob(ScheduledMessage Message, bool IsTakenBack = false, bool IsStored = false, IReadOnlyList<long>? SmsRows = null)
{
    /// <summary>
    /// The app ended while the message was being claimed or moved to another time: it is waiting still, and that is where it goes
    /// out from. Taken for an interrupted one as well, it would be there twice.
    /// </summary>
    public bool StillWaits(IEnumerable<ScheduledMessage> waiting) =>
        !IsStored && waiting.Any(m => m.Id == Message.Id || (Message.Attachments is { } folder && m.Attachments == folder));

    /// <summary>Whether this draft has what was taken back. A text to a group has no folder to know it by.</summary>
    public bool IsBackIn(MessageDraft draft) => IsTakenBack
        && (Message.Attachments is { } folder ? draft.Attachments == folder : draft.Text.Contains(Message.Text.Trim(), StringComparison.Ordinal));
}

/// <summary>Who a message goes to.</summary>
public static class MmsRecipients
{
    /// <summary>
    /// In the form the carrier takes, and each once: a person written in two ways would get the message twice, and it would be paid
    /// twice. Null when one of them is no address at all; nobody may be left out without a word.
    /// </summary>
    public static IReadOnlyList<string>? ToSend(IEnumerable<string> to)
    {
        var people = new List<string>();
        foreach (var address in to.Select(PhoneNumberNormalizer.ToSendAddress))
        {
            if (address is "" or "+")
                return null;
            if (!people.Exists(other => GroupConversation.IsSamePerson(other, address)))
                people.Add(address);
        }

        return people.Count > 0 ? people : null;
    }
}

/// <summary>
/// The id a message goes to the carrier with, which its row keeps. From it the app knows its own rows again, whatever ids the
/// store gives, and which of several attempts an answer is for. What is before the dot stays, the number behind it counts attempts.
/// </summary>
public static class MmsTransactionId
{
    private const int JobLength = 16;

    /// <summary>What the ids of all messages of one job begin with.</summary>
    public static string Prefix(string jobId) => "T" + jobId[..JobLength];

    /// <param name="jobId">A <see cref="Guid"/> in its "N" form.</param>
    /// <param name="index">Which of the messages the job became.</param>
    public static string First(string jobId, int index) => string.Create(CultureInfo.InvariantCulture, $"{Prefix(jobId)}{index:x2}.1");

    /// <summary>For the next attempt. A message another app wrote gets an id of this form.</summary>
    public static string Next(string? id)
    {
        var dot = id?.IndexOf('.') ?? -1;
        return dot == JobLength + 3 && id![0] == 'T' && int.TryParse(id.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt)
            ? string.Create(CultureInfo.InvariantCulture, $"{id.AsSpan(0, dot)}.{attempt + 1}")
            : First(Guid.NewGuid().ToString("N"), 0);
    }

    /// <summary>The part all attempts at one message share.</summary>
    public static string MessageOf(string id) => id.IndexOf('.') is >= 0 and var dot ? id[..dot] : id;
}

public enum MmsSendState
{
    Sent,
    Failed,

    /// <summary>It may or may not have gone out. Only the user decides whether to send it again: each time can cost money.</summary>
    Unconfirmed
}

/// <summary>What Android's answer to a sent message means.</summary>
/// <param name="Failure">As in <see cref="MmsTransfer.Failure"/>.</param>
/// <param name="MessageId">The carrier's id for it, by which a delivery report names it.</param>
public sealed record MmsSendResult(MmsSendState State, int Failure = 0, string? MessageId = null)
{
    // Activity.RESULT_OK and codes of SmsManager.
    private const int Ok = -1;
    private const int HttpFailure = 4;
    private const int IoError = 5;

    /// <param name="code">The broadcast's result code.</param>
    /// <param name="httpStatus">0 when there is none.</param>
    /// <param name="answer">The carrier's M-Send.conf.</param>
    public static MmsSendResult Of(int code, int httpStatus, byte[]? answer)
    {
        if (code == Ok)
        {
            return MmsPdu.Decode(answer, 0) switch
            {
                MmsSendAnswer { Succeeded: true } sent => new MmsSendResult(MmsSendState.Sent, MessageId: sent.MessageId),
                MmsSendAnswer refused => new MmsSendResult(MmsSendState.Failed, refused.ResponseStatus),
                // The carrier took it and said something nobody can read.
                _ => new MmsSendResult(MmsSendState.Unconfirmed, IoError)
            };
        }

        // A server on the way gave up waiting for the carrier's, which may have the message.
        if (httpStatus is 408 or 502 or 504)
            return new MmsSendResult(MmsSendState.Unconfirmed, httpStatus);

        if (httpStatus >= 300)
            return new MmsSendResult(MmsSendState.Failed, httpStatus);

        // Without a status the connection broke, perhaps after the whole message was through. 0 is no code of a failure at all.
        return code is HttpFailure or 0
            ? new MmsSendResult(MmsSendState.Unconfirmed, HttpFailure)
            : new MmsSendResult(MmsSendState.Failed, code);
    }
}

/// <summary>Puts the parts of a message to be sent in order, with the layout (SMIL) that carriers and older phones expect.</summary>
public static class MmsLayout
{
    private const string TextId = "text";

    /// <param name="items">With type, name and content; the ids are given here.</param>
    /// <returns>The layout, the text and the items: the order they are stored and sent in.</returns>
    public static List<MmsPart> Arrange(string? text, IReadOnlyList<MmsPart> items)
    {
        // A text file would be taken for the message's own text, and a layout for its layout.
        var parts = items.Select((item, i) => item with
        {
            ContentType = item.IsText || item.IsSmil ? MmsWellKnown.AnyBytes : item.ContentType,
            ContentId = string.Create(CultureInfo.InvariantCulture, $"item{i + 1}")
        }).ToList();

        // One page for each item, the text on the first.
        var pages = new StringBuilder();
        for (var i = 0; i < Math.Max(1, parts.Count); i++)
        {
            pages.Append("<par dur=\"5000ms\">");
            if (i < parts.Count)
                pages.Append(Element(parts[i]));
            if (i == 0 && text is not null)
                pages.Append($"<text src=\"cid:{TextId}\" region=\"Text\"/>");
            pages.Append("</par>");
        }

        var layout = "<smil><head><layout><root-layout/>"
            + "<region id=\"Image\" top=\"0\" left=\"0\" height=\"80%\" width=\"100%\" fit=\"meet\"/>"
            + "<region id=\"Text\" top=\"80%\" left=\"0\" height=\"20%\" width=\"100%\" fit=\"scroll\"/>"
            + $"</layout></head><body>{pages}</body></smil>";

        if (text is not null)
            parts.Insert(0, new MmsPart("text/plain", null, TextId, Encoding.UTF8.GetBytes(text), "utf-8"));
        parts.Insert(0, new MmsPart("application/smil", "smil.xml", "smil", Encoding.UTF8.GetBytes(layout), "utf-8"));
        return parts;
    }

    private static string Element(MmsPart item) => MmsAttachmentKinds.Of(item.ContentType, item.Name) switch
    {
        MmsAttachmentKind.Photo => $"<img src=\"cid:{item.ContentId}\" region=\"Image\"/>",
        MmsAttachmentKind.Video => $"<video src=\"cid:{item.ContentId}\" region=\"Image\"/>",
        MmsAttachmentKind.Audio => $"<audio src=\"cid:{item.ContentId}\"/>",
        _ => $"<ref src=\"cid:{item.ContentId}\"/>"
    };
}
