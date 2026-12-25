namespace Gheychi.Core.Mms;

/// <summary>A message of the MMS protocol (OMA MMS Encapsulation), as <see cref="MmsPdu"/> reads it.</summary>
public abstract record MmsMessage;

/// <summary>M-Notification.ind: a message waits at the carrier.</summary>
/// <param name="ExpiresAtMs">Unix time, whichever way the carrier wrote it; 0 when it said nothing.</param>
public sealed record MmsNotification(
    string TransactionId,
    string ContentLocation,
    string? From,
    string? Subject,
    long Size,
    long ExpiresAtMs) : MmsMessage;

/// <summary>M-Retrieve.conf: the downloaded message.</summary>
/// <param name="RetrieveStatus">0 when the carrier gave none, which means it worked; see <see cref="Succeeded"/>.</param>
public sealed record MmsRetrieved(
    string? TransactionId,
    string? MessageId,
    string? From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    string? Subject,
    long DateMs,
    int RetrieveStatus,
    IReadOnlyList<MmsPart> Parts) : MmsMessage
{
    public bool Succeeded => RetrieveStatus is 0 or 128;
}

/// <summary>M-Send.conf: the carrier's answer to a message sent from here.</summary>
public sealed record MmsSendAnswer(string? TransactionId, int ResponseStatus, string? ResponseText, string? MessageId) : MmsMessage
{
    public bool Succeeded => ResponseStatus == 128;
}

/// <summary>M-Delivery.ind: what became of a message sent from here, for one of its recipients.</summary>
/// <param name="Status">129 retrieved, 128 expired, 130 rejected, 131 deferred.</param>
public sealed record MmsDeliveryReport(string MessageId, string? To, long DateMs, int Status) : MmsMessage;

/// <param name="ContentType">Without parameters, in lower case.</param>
/// <param name="Name">The file name the sender gave, with any folder taken off.</param>
public sealed record MmsPart(string ContentType, string? Name, string? ContentId, byte[] Data, string? Charset = null)
{
    public bool IsSmil => ContentType == "application/smil";

    /// <summary>Plain text is the message itself, unless it was sent as a file.</summary>
    public bool IsText => ContentType == "text/plain";
}

/// <summary>M-Send.req, before it is encoded.</summary>
public sealed record MmsSendRequest(string TransactionId, IReadOnlyList<string> To, string? Subject, IReadOnlyList<MmsPart> Parts);
