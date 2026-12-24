namespace Gheychi.Core.Mms;

/// <summary>What a multimedia message has besides its text, which is the message's body like any other.</summary>
/// <param name="Attachments">In the sender's order; the text and layout (SMIL) parts are not among them.</param>
/// <param name="Sender">Who wrote it, for a group conversation; null for one sent from here.</param>
/// <param name="Size">Bytes the carrier announced, for a message that is not downloaded yet; 0 when unknown.</param>
/// <param name="ExpiresAtMs">When the carrier drops a message that is not downloaded yet; 0 when unknown.</param>
public sealed record MmsContent(
    string? Subject,
    IReadOnlyList<MmsAttachment> Attachments,
    MmsDownloadState State = MmsDownloadState.Complete,
    string? Sender = null,
    long Size = 0,
    long ExpiresAtMs = 0);

/// <param name="PartId">The row in <c>content://mms/part</c>.</param>
/// <param name="Text">A small text attachment that is shown instead of opened (a vCard); null for everything else.</param>
public sealed record MmsAttachment(long PartId, string ContentType, string? Name, long Size, string? Text = null)
{
    public MmsAttachmentKind Kind => MmsAttachmentKinds.Of(ContentType, Name);
}

public enum MmsAttachmentKind
{
    Photo,
    Video,
    Audio,
    Contact,
    File
}

public enum MmsDownloadState
{
    /// <summary>The message is here; also every message sent from here.</summary>
    Complete,

    /// <summary>Only announced: automatic download is off, or the phone is roaming.</summary>
    Waiting,
    Downloading,
    Failed,

    /// <summary>The carrier no longer has it.</summary>
    Expired
}

public static class MmsAttachmentKinds
{
    public static MmsAttachmentKind Of(string contentType, string? name = null)
    {
        var type = contentType.AsSpan();
        var end = type.IndexOf(';');
        if (end >= 0)
            type = type[..end];
        type = type.Trim();

        if (type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return MmsAttachmentKind.Photo;
        if (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            return MmsAttachmentKind.Video;
        if (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type.Equals("application/ogg", StringComparison.OrdinalIgnoreCase))
            return MmsAttachmentKind.Audio;
        // Some phones send a contact as plain bytes with only its name to tell.
        if (type.Equals("text/x-vcard", StringComparison.OrdinalIgnoreCase)
            || type.Equals("text/vcard", StringComparison.OrdinalIgnoreCase)
            || type.Equals("text/directory", StringComparison.OrdinalIgnoreCase)
            || (type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
                && name?.EndsWith(".vcf", StringComparison.OrdinalIgnoreCase) == true))
            return MmsAttachmentKind.Contact;
        return MmsAttachmentKind.File;
    }
}
