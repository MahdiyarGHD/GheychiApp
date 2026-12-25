using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Gheychi.Core.Services;

namespace Gheychi.Core.Mms;

/// <summary>
/// The messages of the MMS protocol (OMA-TS-MMS_ENC) the app exchanges with a carrier. What it reads comes from strangers,
/// so every length in it is checked against what is really there.
/// </summary>
public static class MmsPdu
{
    public const int MaxPduBytes = 10 * 1024 * 1024;
    public const int MaxParts = 100;

    /// <summary>UTF-8's IANA number, as a short integer.</summary>
    internal const byte Utf8 = 106 | 0x80;

    // For the message's headers, and again for those of all its parts together. Room for thousands of recipients; without
    // a limit, headers of a few octets each take many times their size in memory.
    private const int MaxHeaderBytes = 64 * 1024;

    // An alternative in a related in a mixed. A stranger could nest millions, and run the stack out.
    private const int MaxDepth = 3;

    // The last second DateTimeOffset has: a later date from a stranger would throw where it is shown.
    private const long MaxUnixSeconds = 253_402_300_799;

    // The longest an e-mail address can be. Android compares each one with those it knows, by a pattern that takes seconds for
    // a text of thousands.
    private const int MaxAddressChars = 320;

    private const string PhoneSuffix = "/TYPE=PLMN";
    private const string LayoutId = "smil";

    private static class Field
    {
        public const byte Cc = 0x82;
        public const byte ContentLocation = 0x83;
        public const byte ContentType = 0x84;
        public const byte Date = 0x85;
        public const byte Expiry = 0x88;
        public const byte From = 0x89;
        public const byte MessageId = 0x8B;
        public const byte MessageType = 0x8C;
        public const byte Version = 0x8D;
        public const byte MessageSize = 0x8E;
        public const byte ResponseStatus = 0x92;
        public const byte ResponseText = 0x93;
        public const byte Status = 0x95;
        public const byte Subject = 0x96;
        public const byte To = 0x97;
        public const byte TransactionId = 0x98;
        public const byte RetrieveStatus = 0x99;
    }

    private static class MessageType
    {
        public const byte SendRequest = 0x80;
        public const byte SendAnswer = 0x81;
        public const byte Notification = 0x82;
        public const byte NotifyResponse = 0x83;
        public const byte Retrieved = 0x84;
        public const byte Acknowledge = 0x85;
        public const byte Delivery = 0x86;
    }

    private static class PartField
    {
        public const byte ContentLocation = 0x8E;
        public const byte ContentId = 0xC0;
        public const byte Disposition = 0xC5;
        public const byte OldDisposition = 0xAE;
    }

    /// <summary>WSP later gave the names a second number; the first is the one Android writes.</summary>
    private static class Parameter
    {
        public const byte Q = 0x80;
        public const byte Charset = 0x81;
        public const byte Name = 0x85;
        public const byte FileName = 0x86;
        public const byte RelatedType = 0x89;
        public const byte Start = 0x8A;
        public const byte NewName = 0x97;
        public const byte NewFileName = 0x98;
    }

    private const byte AddressPresent = 0x80;
    private const byte InsertAddress = 0x81;
    private const byte RelativeTime = 0x81;
    private const byte Version12 = 0x92;
    private const byte StatusRetrieved = 0x81;
    private const byte StatusDeferred = 0x83;

    /// <summary>
    /// Null for anything malformed, cut short, or of a type the app does not read. Never throws on content. Text parts
    /// come out in UTF-8, whatever the sender wrote them in.
    /// </summary>
    /// <param name="nowMs">What a relative expiry counts from; also the date of a message that names none.</param>
    public static MmsMessage? Decode(ReadOnlyMemory<byte> pdu, long nowMs)
    {
        if (pdu.Length > MaxPduBytes)
            return null;

        try
        {
            return Read(pdu.Span, nowMs);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static MmsMessage? Read(ReadOnlySpan<byte> pdu, long nowMs)
    {
        byte type = 0, retrieveStatus = 0;
        byte? responseStatus = null, status = null;
        string? transactionId = null, messageId = null, location = null, from = null, subject = null, responseText = null;
        List<string> to = [], cc = [];
        long size = 0, expiresAtMs = 0, dateMs = nowMs;
        PartHead? content = null;

        var reader = new MmsPduReader(pdu[..Math.Min(pdu.Length, MaxHeaderBytes)]);
        while (!reader.AtEnd && content is null)
        {
            if (reader.Peek() < 0x80)
            {
                // A header the carrier made up: its name, then its value. A zero alone is padding, or the end of a text
                // that the length before it did not count.
                if (!reader.Text().IsEmpty)
                    reader.SkipValue();
                continue;
            }

            switch (reader.Octet())
            {
                case Field.MessageType: type = reader.Octet(); break;
                case Field.TransactionId: transactionId = reader.Latin1(); break;
                case Field.MessageId: messageId = reader.Latin1(); break;
                case Field.ContentLocation: location = reader.Latin1(); break;
                case Field.Subject: subject = TextOrNull(reader.EncodedText()); break;
                case Field.ResponseText: responseText = TextOrNull(reader.EncodedText()); break;
                case Field.To: AddAddress(to, reader.EncodedText()); break;
                case Field.Cc: AddAddress(cc, reader.EncodedText()); break;
                case Field.From:
                    var sender = reader.Block();
                    if (sender.Octet() == AddressPresent)
                        from = Address(sender.EncodedText());
                    break;
                case Field.Date: dateMs = ToUnixMs(reader.Integer(), 0); break;
                case Field.Expiry:
                    var expiry = reader.Block();
                    var startMs = expiry.Octet() == RelativeTime ? nowMs : 0;
                    expiresAtMs = ToUnixMs(expiry.Integer(), startMs);
                    break;
                case Field.MessageSize: size = reader.Integer(); break;
                case Field.ResponseStatus: responseStatus = reader.Octet(); break;
                case Field.RetrieveStatus: retrieveStatus = reader.Octet(); break;
                case Field.Status: status = reader.Octet(); break;
                case Field.ContentType:
                    content = new PartHead();
                    ReadContentType(ref reader, content);
                    break;
                default: reader.SkipValue(); break;
            }
        }

        switch (type)
        {
            case MessageType.Notification when transactionId is not null && !string.IsNullOrEmpty(location):
                return new MmsNotification(transactionId, location, from, subject, size, expiresAtMs);
            case MessageType.SendAnswer when responseStatus is { } answer:
                return new MmsSendAnswer(transactionId, answer, responseText, messageId);
            case MessageType.Delivery when messageId is not null && status is { } outcome:
                return new MmsDeliveryReport(messageId, to.FirstOrDefault(), dateMs, outcome);
            case MessageType.Retrieved:
                var body = pdu[reader.Position..];
                var headerRoom = MaxHeaderBytes;
                var parts = content is null || body.IsEmpty ? null : ReadBody(body, content, ref headerRoom, 0);
                var message = new MmsRetrieved(transactionId, messageId, from, to, cc, subject, dateMs, retrieveStatus, parts ?? []);
                // Without a body it was cut short, unless the carrier says it has none to give.
                return parts is null && message.Succeeded ? null : message;
            default:
                return null;
        }
    }

    private static List<MmsPart> ReadBody(ReadOnlySpan<byte> body, PartHead content, ref int headerRoom, int depth)
    {
        if (depth == MaxDepth
            || (!content.Type.StartsWith("application/vnd.wap.multipart.", StringComparison.Ordinal)
                && !content.Type.StartsWith("multipart/", StringComparison.Ordinal)))
            return [content.ToPart(body)];

        var reader = new MmsPduReader(body);
        var count = reader.UintVar();
        if (count > MaxParts)
            throw new InvalidDataException("Too many parts.");

        var parts = new List<MmsPart>();
        for (var i = 0; i < count; i++)
        {
            var headersLength = reader.UintVar();
            var dataLength = reader.UintVar();
            if (headersLength > headerRoom)
                throw new InvalidDataException("Part headers too long.");

            headerRoom -= headersLength;
            var head = ReadPartHead(reader.Take(headersLength));
            parts.AddRange(ReadPart(reader.Take(dataLength), head, ref headerRoom, depth + 1));
            if (parts.Count > MaxParts)
                throw new InvalidDataException("Too many parts.");
        }

        return parts;
    }

    private static List<MmsPart> ReadPart(ReadOnlySpan<byte> data, PartHead head, ref int headerRoom, int depth)
    {
        try
        {
            var parts = ReadBody(data, head, ref headerRoom, depth);
            // Alternatives are one content in several forms, the plainest first: the one Android keeps too.
            return parts.Count > 1 && head.Type.EndsWith("alternative", StringComparison.Ordinal) ? [parts[0]] : parts;
        }
        catch (InvalidDataException)
        {
            // Not the multipart it says it is. The parts beside it are still good.
            return [head.ToPart(data)];
        }
    }

    private static PartHead ReadPartHead(ReadOnlySpan<byte> headers)
    {
        var head = new PartHead();
        var reader = new MmsPduReader(headers);
        try
        {
            ReadContentType(ref reader, head);
            while (!reader.AtEnd)
            {
                if (reader.Peek() < 0x80)
                {
                    var name = reader.Text();
                    if (Ascii.EqualsIgnoreCase(name, "Content-Transfer-Encoding"u8))
                        head.TransferEncoding = reader.Latin1();
                    else if (!name.IsEmpty)
                        reader.SkipValue();
                    continue;
                }

                switch (reader.Octet())
                {
                    case PartField.ContentId: head.ContentId = reader.EncodedText().Trim('"', '<', '>'); break;
                    case PartField.ContentLocation: head.Location = reader.EncodedText(); break;
                    // Not every carrier writes this one as it should: without a length there is no file name in it.
                    case PartField.Disposition or PartField.OldDisposition when reader.Peek() < 0x20:
                        var disposition = reader.Block();
                        disposition.SkipValue();
                        ReadParameters(ref disposition, head);
                        break;
                    default: reader.SkipValue(); break;
                }
            }
        }
        catch (InvalidDataException)
        {
            // The part's length still tells where it ends: better a photo without a name than no photo.
        }

        return head;
    }

    private static void ReadContentType(ref MmsPduReader reader, PartHead head)
    {
        if (reader.Peek() >= 0x20)
        {
            head.Type = reader.MediaType();
            return;
        }

        var block = reader.Block();
        head.Type = block.MediaType();
        ReadParameters(ref block, head);
    }

    private static void ReadParameters(ref MmsPduReader reader, PartHead head)
    {
        while (!reader.AtEnd)
        {
            var parameter = reader.Peek() >= 0x80
                ? reader.Octet()
                : reader.Latin1().ToLowerInvariant() switch
                {
                    "charset" => Parameter.Charset,
                    "name" => Parameter.Name,
                    "filename" => Parameter.FileName,
                    _ => (byte)0
                };
            switch (parameter)
            {
                case Parameter.Charset:
                    head.Charset = reader.Peek() is >= 0x20 and < 0x80
                        ? reader.Latin1().Trim('"')
                        : MmsWellKnown.Charset(reader.Integer());
                    break;
                case Parameter.Name or Parameter.NewName: head.Name = reader.EncodedText(); break;
                case Parameter.FileName or Parameter.NewFileName: head.FileName = reader.EncodedText(); break;
                case Parameter.Q: reader.UintVar(); break;
                default: reader.SkipValue(); break;
            }
        }
    }

    /// <summary>What the headers of a part say, as far as they could be read.</summary>
    private sealed class PartHead
    {
        public string Type = MmsWellKnown.AnyBytes;
        public string? Name;
        public string? FileName;
        public string? Location;
        public string? ContentId;
        public string? Charset;
        public string? TransferEncoding;

        public MmsPart ToPart(ReadOnlySpan<byte> data)
        {
            data = Unwrapped(data, TransferEncoding);
            var part = new MmsPart(Type, PlainName(Name) ?? PlainName(FileName) ?? PlainName(Location), ContentId, [], Charset);
            return part.IsText
                ? part with { Data = MmsWellKnown.ToUtf8(data, Charset), Charset = "utf-8" }
                : part with { Data = data.ToArray() };
        }
    }

    /// <summary>Undoes what mail does to get data through as plain letters. What does not fit its encoding stays as it came.</summary>
    private static ReadOnlySpan<byte> Unwrapped(ReadOnlySpan<byte> data, string? encoding)
    {
        if ("base64".Equals(encoding, StringComparison.OrdinalIgnoreCase))
        {
            var bytes = new byte[Base64.GetMaxDecodedFromUtf8Length(data.Length)];
            return Base64.DecodeFromUtf8(data, bytes, out _, out var written) == OperationStatus.Done ? bytes.AsSpan(0, written) : data;
        }

        if (!"quoted-printable".Equals(encoding, StringComparison.OrdinalIgnoreCase))
            return data;

        var decoded = new byte[data.Length];
        var length = 0;
        for (var i = 0; i < data.Length; i++)
        {
            var rest = data[(i + 1)..];
            if (data[i] == '=' && rest.StartsWith("\r\n"u8))
            {
                i += 2;
            }
            else if (data[i] == '=' && rest.Length >= 2
                && byte.TryParse(rest[..2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var octet))
            {
                decoded[length++] = octet;
                i += 2;
            }
            else
            {
                decoded[length++] = data[i];
            }
        }

        return decoded.AsSpan(0, length);
    }

    /// <summary>
    /// Only the name in what a stranger calls a file: no folders, drives or control characters, nor those that turn the
    /// reading direction, with which "gpj.apk" passes for a photo.
    /// </summary>
    private static string? PlainName(string? name)
    {
        if (name is null)
            return null;

        name = string.Concat(name.Where(c =>
            !char.IsControl(c) && c is not ((>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')))).Trim('"');
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..].TrimStart('.', ' ');
        if (name is [var drive, ':', ..] && char.IsAsciiLetter(drive))
            name = name[(name.LastIndexOf(':') + 1)..].TrimStart('.', ' ');
        return TextOrNull(name.TrimEnd());
    }

    private static string? TextOrNull(string text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static string? Address(string text)
    {
        var suffix = text.IndexOf("/TYPE=", StringComparison.OrdinalIgnoreCase);
        var address = (suffix < 0 ? text : text[..suffix]).Trim();
        // Not cut: half an address is somebody else's.
        return address.Length <= MaxAddressChars ? TextOrNull(address) : null;
    }

    private static void AddAddress(List<string> addresses, string text)
    {
        if (Address(text) is { } address)
            addresses.Add(address);
    }

    private static long ToUnixMs(long seconds, long startMs) =>
        startMs + Math.Min(seconds, MaxUnixSeconds - startMs / 1000 - 1) * 1000;

    /// <summary>
    /// M-Send.req. The carrier fills in the sender. Text parts go out in UTF-8, taken as that when they name no charset;
    /// a layout (SMIL) among the parts makes the others belong to it.
    /// </summary>
    public static byte[] EncodeSend(MmsSendRequest request)
    {
        var writer = new MmsPduWriter(request.Parts.Sum(p => p.Data.Length) + 1024);
        WriteStart(writer, MessageType.SendRequest, request.TransactionId);
        writer.Octets(Field.From, 1, InsertAddress);
        foreach (var recipient in request.To)
        {
            // The protocol's phone numbers have no spaces; the ones people type do.
            var address = PhoneNumberNormalizer.ToSendAddress(recipient);
            writer.Octets(Field.To);
            writer.EncodedText(PhoneNumberNormalizer.IsAlphanumeric(address) ? address : address + PhoneSuffix);
        }

        if (!string.IsNullOrWhiteSpace(request.Subject))
        {
            writer.Octets(Field.Subject);
            writer.EncodedText(request.Subject);
        }

        writer.Octets(Field.ContentType);
        if (request.Parts.FirstOrDefault(p => p.IsSmil) is { } layout)
        {
            var related = new MmsPduWriter();
            related.MediaType("application/vnd.wap.multipart.related");
            related.Octets(Parameter.Start);
            related.Text($"<{IdOf(layout)}>");
            related.Octets(Parameter.RelatedType);
            related.MediaType(layout.ContentType);
            writer.Block(related);
        }
        else
        {
            writer.MediaType("application/vnd.wap.multipart.mixed");
        }

        writer.UintVar(request.Parts.Count);
        foreach (var part in request.Parts)
            WritePart(writer, part);
        return writer.ToArray();
    }

    /// <summary>M-NotifyResp.ind: the announced message was fetched, or will be later.</summary>
    public static byte[] EncodeNotifyResponse(string transactionId, bool retrieved)
    {
        var writer = new MmsPduWriter();
        WriteStart(writer, MessageType.NotifyResponse, transactionId);
        writer.Octets(Field.Status, retrieved ? StatusRetrieved : StatusDeferred);
        return writer.ToArray();
    }

    /// <summary>M-Acknowledge.ind: the message is stored here, and the carrier may drop it.</summary>
    public static byte[] EncodeAcknowledge(string transactionId)
    {
        var writer = new MmsPduWriter();
        WriteStart(writer, MessageType.Acknowledge, transactionId);
        return writer.ToArray();
    }

    // The protocol wants these three first, in this order.
    private static void WriteStart(MmsPduWriter writer, byte type, string transactionId)
    {
        writer.Octets(Field.MessageType, type, Field.TransactionId);
        writer.Text(Encoding.Latin1.GetBytes(transactionId));
        writer.Octets(Field.Version, Version12);
    }

    private static void WritePart(MmsPduWriter writer, MmsPart part)
    {
        var data = part.IsText ? MmsWellKnown.ToUtf8(part.Data, part.Charset) : part.Data;

        var type = new MmsPduWriter();
        type.MediaType(part.ContentType);
        if (part.Name is not null)
        {
            type.Octets(Parameter.Name);
            type.Text(part.Name);
        }

        if (part.IsText || "utf-8".Equals(part.Charset, StringComparison.OrdinalIgnoreCase))
            type.Octets(Parameter.Charset, Utf8);

        var headers = new MmsPduWriter();
        headers.Block(type);
        if (IdOf(part) is { } id)
        {
            headers.Octets(PartField.ContentId);
            headers.Text($"\"<{id}>");
        }

        if (part.Name is not null)
        {
            headers.Octets(PartField.ContentLocation);
            headers.Text(part.Name);
        }

        writer.UintVar(headers.Length);
        writer.UintVar(data.Length);
        writer.Append(headers);
        writer.Octets(data);
    }

    // The message names its layout by id, so that one part cannot do without.
    private static string? IdOf(MmsPart part) => part.ContentId?.Trim('<', '>') ?? (part.IsSmil ? LayoutId : null);
}
