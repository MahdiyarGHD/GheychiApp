using System.Text;
using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class MmsPduTests
{
    private const long NowMs = 1_800_000_000_000;
    private const long Day2024Ms = 1_704_067_200_000;

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, .. Enumerable.Range(0, 194).Select(i => (byte)i), 0xFF, 0xD9];

    // The fixtures are written by hand from OMA-TS-MMS_ENC and WAP-230: numbers are octets, texts are their UTF-8 octets.
    private static byte[] Octets(params object[] items) => items.SelectMany(item => item switch
    {
        int octet => [(byte)octet],
        string text => Encoding.UTF8.GetBytes(text),
        _ => (byte[])item
    }).ToArray();

    /// <summary>Value-length and value.</summary>
    private static byte[] Block(params object[] items)
    {
        var value = Octets(items);
        return value.Length <= 30 ? [(byte)value.Length, .. value] : [31, .. UintVar(value.Length), .. value];
    }

    private static byte[] Part(byte[] headers, byte[] data) => [.. UintVar(headers.Length), .. UintVar(data.Length), .. headers, .. data];

    private static byte[] UintVar(int value) =>
        value < 128 ? [(byte)value] : [.. UintVar(value >> 7).Select(o => (byte)(o | 0x80)), (byte)(value & 0x7F)];

    private static readonly byte[] RelativeNotification = Octets(
        0x8C, 0x82,
        0x98, "T-77", 0,
        0x8D, 0x92,
        0x89, 0x19, 0x80, "+989120000001/TYPE=PLMN", 0,
        0x96, 0x0B, 0xEA, 0x7F, "سلام", 0,
        0x8A, 0x80,
        0x8E, 0x03, 0x01, 0x86, 0xA0,
        0x88, 0x05, 0x81, 0x03, 0x02, 0xA3, 0x00,
        0x83, "http://mmsc.example/a1", 0);

    private static readonly byte[] AbsoluteNotification = Octets(
        0x8C, 0x82,
        0x98, "T-78", 0,
        0x8D, 0x90,
        0x88, 0x06, 0x80, 0x04, 0x65, 0x92, 0x00, 0x80,
        0x83, "http://mmsc.example/a2", 0);

    private static readonly byte[] RetrievedHeaders = Octets(
        0x8C, 0x84,
        0x98, "T-79", 0,
        0x8D, 0x92,
        0x8B, "mid-1@mmsc.example", 0,
        0x85, 0x04, 0x65, 0x92, 0x00, 0x80,
        0x89, 0x19, 0x80, "+989120000001/TYPE=PLMN", 0,
        0x97, "+989120000002/TYPE=PLMN", 0,
        0x97, 0x19, 0xEA, "+989120000003/TYPE=PLMN", 0,
        0x82, "sara@example.com", 0,
        0x96, "Hi", 0,
        0x99, 0x80);

    private static readonly byte[] RelatedRetrieved = Octets(
        RetrievedHeaders,
        0x84, 0x1B, 0xB3, 0x89, "application/smil", 0, 0x8A, "<smil>", 0,
        0x03,
        Part(Octets(Block("application/smil", 0, 0x85, "s.smil", 0), 0xC0, 0x22, "<smil>", 0), Octets("<smil/>")),
        Part(Octets(0x05, 0x83, 0x81, 0xEA, 0x85, 0x00, 0x8E, "text.txt", 0), Octets("سلام دنیا")),
        Part(Octets(Block(0x9E, 0x85, 0x7F, "عکس.jpg", 0), 0xC0, 0x22, "<p1>", 0), Jpeg));

    private static readonly byte[] MixedRetrieved = Octets(
        RetrievedHeaders,
        0x84, 0xA3,
        0x02,
        Part(Octets(0x83), Octets("Hello")),
        Part(Octets(0xA0, 0xAE, 0x0B, 0x81, 0x98, 0x22, "a/b.png", 0), Octets("png")));

    // As a mail gateway sends it: a letter in two forms with its picture, and a photo in base64.
    private static readonly byte[] NestedRetrieved = Octets(
        RetrievedHeaders,
        0x84, 0xA3,
        0x02,
        Part([0xB3], Octets(
            0x02,
            Part([0xA6], Octets(0x02, Part([0x83], Octets("Hello")), Part([0x82], Octets("<b>Hello</b>")))),
            Part([0xA0], Octets("png")))),
        Part(Octets(0x9E, "Content-Transfer-Encoding", 0, "base64", 0), Octets("/9j/\r\n4A==\r\n")));

    private static readonly byte[] Accepted = Octets(
        0x8C, 0x81, 0x98, "T-80", 0, 0x8D, 0x92, 0x92, 0x80, 0x8B, "mid-2", 0);

    private static readonly byte[] Refused = Octets(
        0x8C, 0x81, 0x98, "T-81", 0, 0x8D, 0x92, 0x92, 0xE1, 0x93, 0x09, 0xEA, "Refused", 0);

    private static readonly byte[] Delivery = Octets(
        0x8C, 0x86, 0x8D, 0x92, 0x8B, "mid-2", 0, 0x97, "+989120000002/TYPE=PLMN", 0,
        0x85, 0x04, 0x65, 0x92, 0x00, 0x80, 0x95, 0x81);

    private static readonly byte[][] Fixtures =
        [RelativeNotification, AbsoluteNotification, RelatedRetrieved, MixedRetrieved, NestedRetrieved, Accepted, Refused, Delivery];

    private static T Decode<T>(byte[] pdu) where T : MmsMessage => Assert.IsType<T>(MmsPdu.Decode(pdu, NowMs));

    private static MmsPart DecodePart(byte[] headers, byte[] data) =>
        Assert.Single(Decode<MmsRetrieved>(Octets(RetrievedHeaders, 0x84, 0xA3, 0x01, Part(headers, data))).Parts);

    [Fact]
    public void Notification_counts_a_relative_expiry_from_now()
    {
        var message = Decode<MmsNotification>(RelativeNotification);

        Assert.Equal(
            new MmsNotification("T-77", "http://mmsc.example/a1", "+989120000001", "سلام", 100_000, NowMs + 172_800_000),
            message);
    }

    [Fact]
    public void Notification_takes_an_absolute_expiry_and_may_leave_the_rest_out() =>
        Assert.Equal(
            new MmsNotification("T-78", "http://mmsc.example/a2", null, null, 0, Day2024Ms),
            Decode<MmsNotification>(AbsoluteNotification));

    // Anything later than year 9999 throws in DateTimeOffset, far from here.
    [Theory]
    [InlineData(0x80)]
    [InlineData(0x81)]
    public void An_absurd_expiry_stays_a_date(int token)
    {
        var pdu = Octets(0x8C, 0x82, 0x98, "T", 0, 0x83, "http://mmsc.example/a", 0,
            0x88, 0x0A, token, 0x08, 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);

        Assert.Equal(9999, DateTimeOffset.FromUnixTimeMilliseconds(Decode<MmsNotification>(pdu).ExpiresAtMs).Year);
    }

    [Theory]
    [InlineData(0x98)]
    [InlineData(0x83)]
    public void Notification_without_its_id_or_location_is_nothing(int only) =>
        Assert.Null(MmsPdu.Decode(Octets(0x8C, 0x82, only, "http://mmsc.example/a", 0), NowMs));

    [Fact]
    public void Retrieved_message_with_layout_text_and_photo()
    {
        var message = Decode<MmsRetrieved>(RelatedRetrieved);

        Assert.Equal("T-79", message.TransactionId);
        Assert.Equal("mid-1@mmsc.example", message.MessageId);
        Assert.Equal("+989120000001", message.From);
        Assert.Equal(["+989120000002", "+989120000003"], message.To);
        Assert.Equal(["sara@example.com"], message.Cc);
        Assert.Equal("Hi", message.Subject);
        Assert.Equal(Day2024Ms, message.DateMs);
        Assert.True(message.Succeeded);
        Assert.Collection(message.Parts,
            smil =>
            {
                Assert.True(smil.IsSmil);
                Assert.Equal("s.smil", smil.Name);
                Assert.Equal("smil", smil.ContentId);
            },
            text =>
            {
                Assert.True(text.IsText);
                Assert.Equal("سلام دنیا", Encoding.UTF8.GetString(text.Data));
                Assert.Equal("utf-8", text.Charset);
                Assert.Equal("text.txt", text.Name);
            },
            photo =>
            {
                Assert.Equal("image/jpeg", photo.ContentType);
                Assert.Equal("عکس.jpg", photo.Name);
                Assert.Equal("p1", photo.ContentId);
                Assert.Equal(Jpeg, photo.Data);
            });
    }

    [Fact]
    public void Retrieved_message_without_layout()
    {
        var parts = Decode<MmsRetrieved>(MixedRetrieved).Parts;

        Assert.Equal(["text/plain", "image/png"], parts.Select(p => p.ContentType));
        Assert.Equal("Hello", Encoding.UTF8.GetString(parts[0].Data));
        Assert.Equal("b.png", parts[1].Name);
    }

    // Android's own code takes seconds over an address of thousands of characters.
    [Fact]
    public void Addresses_longer_than_any_are_left_out()
    {
        var tooLong = "a" + new string(' ', 60_000) + "b";
        var longest = new string('a', 308) + "@example.com";
        var message = Decode<MmsRetrieved>(Octets(
            0x8C, 0x84, 0x89, 0x1F, UintVar(tooLong.Length + 2), 0x80, tooLong, 0, 0x97, longest, 0, 0x97, "+989120000001", 0, 0x84, 0x83, "Hello"));

        Assert.Null(message.From);
        Assert.Equal([longest, "+989120000001"], message.To);
        Assert.Empty(Decode<MmsRetrieved>(Octets(0x8C, 0x84, 0x97, "a" + longest, 0, 0x84, 0x83, "Hello")).To);
    }

    [Fact]
    public void A_body_that_is_not_multipart_is_the_only_part()
    {
        var part = Assert.Single(Decode<MmsRetrieved>(Octets(RetrievedHeaders, 0x84, 0x83, "Hello")).Parts);

        Assert.Equal(("text/plain", "Hello"), (part.ContentType, Encoding.UTF8.GetString(part.Data)));
    }

    [Fact]
    public void Retrieved_message_with_long_lengths_a_type_in_words_and_no_date()
    {
        var message = Decode<MmsRetrieved>(Octets(
            0x8C, 0x84,
            0x89, 0x1F, 0x80, 0x19, 0x80, "+989120000001/TYPE=PLMN", 0,
            0x82, "+989120000002/TYPE=PLMN", 0,
            0xA0, Block(0x81, Block(0xEA, "+989120000009/TYPE=PLMN", 0)),
            0xA1, 0x06, 0x81, 0x04, 0x65, 0x92, 0x00, 0x80,
            0x82, 0x12, 0xEA, "sara@example.com", 0,
            0x84, Block("application/vnd.wap.multipart.related", 0, "start", 0, 0x22, "<a>", 0, 0x89, "application/smil", 0),
            0x02,
            Part(Octets("text/plain", 0, 0xC5, Block("attachment", 0, "x-level", 0, 0x81, "filename", 0, 0x22, "a.txt", 0)), []),
            Part([], Jpeg)));

        Assert.Equal("+989120000001", message.From);
        Assert.Equal(["+989120000002", "sara@example.com"], message.Cc);
        Assert.Equal(NowMs, message.DateMs);
        Assert.Equal([("text/plain", "a.txt", 0), ("application/octet-stream", null, Jpeg.Length)],
            message.Parts.Select(p => (p.ContentType, p.Name, p.Data.Length)));
    }

    [Fact]
    public void Multiparts_inside_are_taken_apart_and_of_alternatives_the_first_is_kept()
    {
        var parts = Decode<MmsRetrieved>(NestedRetrieved).Parts;

        Assert.Equal(["text/plain", "image/png", "image/jpeg"], parts.Select(p => p.ContentType));
        Assert.Equal("Hello", Encoding.UTF8.GetString(parts[0].Data));
        Assert.Equal([0xFF, 0xD8, 0xFF, 0xE0], parts[2].Data);
    }

    [Fact]
    public void A_multipart_inside_that_cannot_be_read_is_a_file()
    {
        // With the boundaries of mail, not the lengths of WSP.
        var mail = Octets("--b\r\nContent-Type: text/plain\r\n\r\nHello\r\n--b--");

        var parts = Decode<MmsRetrieved>(Octets(RetrievedHeaders, 0x84, 0xA3, 0x02, Part([0x8F], mail), Part([0x9E], Jpeg))).Parts;

        Assert.Equal(["multipart/alternative", "image/jpeg"], parts.Select(p => p.ContentType));
        Assert.Equal(mail, parts[0].Data);
    }

    [Theory]
    [InlineData("BASE64", "2LPZhNin2YU=", "سلام")]
    [InlineData("base64", "not*base64", "not*base64")]
    [InlineData("Quoted-Printable", "=D8=B3=D9=84=\r\n=D8=A7=D9=85 1+1=3D2", "سلام 1+1=2")]
    [InlineData("quoted-printable", "a=zz=4", "a=zz=4")]
    [InlineData("binary", "a=3D", "a=3D")]
    public void Transfer_encodings_of_mail_are_undone(string encoding, string sent, string expected) =>
        Assert.Equal(expected, Encoding.UTF8.GetString(
            DecodePart(Octets(0x83, "Content-Transfer-Encoding", 0, encoding, 0), Octets(sent)).Data));

    [Fact]
    public void A_carriers_refusal_to_deliver_needs_no_body()
    {
        var message = Decode<MmsRetrieved>(Octets(0x8C, 0x84, 0x8D, 0x92, 0x99, 0xE2, 0x9A, "Gone", 0));

        Assert.Equal(0xE2, message.RetrieveStatus);
        Assert.False(message.Succeeded);
        Assert.Empty(message.Parts);
    }

    [Fact]
    public void A_message_of_a_subject_alone_is_a_message()
    {
        var message = Decode<MmsRetrieved>(Octets(RetrievedHeaders, 0x84, 0xA3, 0x00));

        Assert.Equal("Hi", message.Subject);
        Assert.Empty(message.Parts);
    }

    // Taken for a whole message it would be acknowledged, and the carrier would delete the only complete copy.
    [Fact]
    public void A_retrieved_message_cut_short_is_nothing()
    {
        foreach (var whole in new[] { RelatedRetrieved, MixedRetrieved })
            for (var length = 0; length < whole.Length; length++)
                Assert.Null(MmsPdu.Decode(whole.AsMemory(0, length), NowMs));
    }

    [Fact]
    public void Answer_to_a_sent_message()
    {
        var accepted = Decode<MmsSendAnswer>(Accepted);
        Assert.Equal(new MmsSendAnswer("T-80", 128, null, "mid-2"), accepted);
        Assert.True(accepted.Succeeded);

        var refused = Decode<MmsSendAnswer>(Refused);
        Assert.Equal(new MmsSendAnswer("T-81", 0xE1, "Refused", null), refused);
        Assert.False(refused.Succeeded);
    }

    [Fact]
    public void Delivery_report() =>
        Assert.Equal(new MmsDeliveryReport("mid-2", "+989120000002", Day2024Ms, 129), Decode<MmsDeliveryReport>(Delivery));

    [Theory]
    [InlineData(0x80)]
    [InlineData(0x83)]
    [InlineData(0x88)]
    public void Types_the_app_does_not_read_are_nothing(int type) =>
        Assert.Null(MmsPdu.Decode(Octets(0x8C, type, 0x98, "T", 0, 0x8D, 0x92, 0x83, "http://mmsc.example/a", 0), NowMs));

    [Fact]
    public void Unknown_headers_are_skipped_by_the_form_of_their_value()
    {
        var pdu = Octets(
            0x8C, 0x82,
            0xB7, "app.example", 0,
            0xBC, 0x80,
            0xAD, 0x02, 0x98, 0x83,
            0xA0, Block(0x81, "+989120000009", 0),
            0xAA, 0x1F, 0x81, 0x00, new byte[128],
            "X-Carrier-Note", 0, "vip", 0,
            "X-Carrier-Level", 0, 0x85,
            0x98, "T-1", 0,
            0x83, "http://mmsc.example/a", 0);

        Assert.Equal("T-1", Decode<MmsNotification>(pdu).TransactionId);
    }

    // Refusing the message for them would lose it: a notification comes once.
    [Fact]
    public void Zeros_between_and_after_headers_are_skipped()
    {
        Assert.Equal(Decode<MmsNotification>(RelativeNotification), Decode<MmsNotification>(Octets(RelativeNotification, 0, 0)));
        // The length of the subject does not count the zero that ends it.
        Assert.Equal("T", Decode<MmsNotification>(
            Octets(0x8C, 0x82, 0x96, 0x03, 0xEA, "Hi", 0, 0x98, "T", 0, 0x83, "http://mmsc.example/a", 0)).TransactionId);
    }

    [Fact]
    public void A_text_ends_at_its_zero_whatever_its_length_says()
    {
        var message = Decode<MmsNotification>(Octets(AbsoluteNotification,
            0x96, Block(0xEA, "Hi", 0, "x", 0), 0x89, Block(0x80, Block(0xEA, "+989120000001", 0, "x"))));

        Assert.Equal(("Hi", "+989120000001"), (message.Subject, message.From));
    }

    [Fact]
    public void Unknown_part_headers_and_parameters_are_skipped()
    {
        var part = DecodePart(
            Octets(Block(0x9E, 0x80, 0x81, 0x00, 0x90, 0x00, 0x8E, 0x02, 0x01, 0x00, "x-level", 0, 0x85, "NAME", 0, "p.jpg", 0),
                "X-Note", 0, "a", 0, 0x86, 0x80, 0xAE, "attachment", 0, 0xC0, 0x22, "<p>", 0),
            Jpeg);

        Assert.Equal(("image/jpeg", "p.jpg", "p"), (part.ContentType, part.Name, part.ContentId));
    }

    [Fact]
    public void A_contact_card_keeps_its_octets_and_charset()
    {
        var part = DecodePart(Block(0x87, 0x81, 0xEA), Octets("BEGIN:VCARD"));

        Assert.Equal(("text/x-vcard", "utf-8", "BEGIN:VCARD"), (part.ContentType, part.Charset, Encoding.UTF8.GetString(part.Data)));
    }

    // The part's length still tells where it ends, so nothing of what was sent is lost.
    [Fact]
    public void A_part_with_unreadable_headers_keeps_its_bytes()
    {
        var parts = Decode<MmsRetrieved>(Octets(RetrievedHeaders, 0x84, 0xA3, 0x03,
            Part(Octets(0x9E, 0x8E, "no end"), Jpeg),
            Part(Octets(0x1E, 0x9E), Jpeg),
            Part(Octets(0x83), Octets("Hello")))).Parts;

        Assert.Equal(["image/jpeg", "application/octet-stream", "text/plain"], parts.Select(p => p.ContentType));
        Assert.All(parts.Take(2), p => Assert.Equal(Jpeg, p.Data));
    }

    [Theory]
    [InlineData(0x02, "text/html")]
    [InlineData(0x07, "text/x-vcard")]
    [InlineData(0x1D, "image/gif")]
    [InlineData(0x1E, "image/jpeg")]
    [InlineData(0x20, "image/png")]
    [InlineData(0x26, "application/vnd.wap.multipart.alternative")]
    [InlineData(0x33, "application/vnd.wap.multipart.related")]
    [InlineData(0x3E, "application/vnd.wap.mms-message")]
    [InlineData(0x48, "application/vnd.oma.drm.message")]
    [InlineData(0x50, "video/*")]
    [InlineData(0x52, "application/mikey")]
    [InlineData(0x7F, "application/octet-stream")]
    public void Well_known_content_types(int code, string expected) =>
        Assert.Equal(expected, DecodePart(Octets(code | 0x80), [1]).ContentType);

    [Fact]
    public void A_content_type_in_words_loses_its_parameters_and_capitals() =>
        Assert.Equal("video/3gpp", DecodePart(Octets("Video/3GPP; codecs=x", 0), [1]).ContentType);

    [Fact]
    public void Text_is_decoded_by_its_charset()
    {
        const string persian = "سلام";
        const string latin = "Grüße";

        Assert.Equal(persian, Text([0xEA], Encoding.UTF8.GetBytes(persian)));
        Assert.Equal("Hello", Text([0xEA], [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Hello")]));
        Assert.Equal("Hello", Text([0x83], Encoding.ASCII.GetBytes("Hello")));
        Assert.Equal(latin, Text([0x84], Encoding.Latin1.GetBytes(latin)));
        Assert.Equal(latin, Text(Octets("ISO-8859-1", 0), Encoding.Latin1.GetBytes(latin)));

        byte[] utf16 = [0x02, 0x03, 0xF7];
        var bigEndian = Encoding.BigEndianUnicode.GetBytes(persian);
        var littleEndian = Encoding.Unicode.GetBytes(persian);
        Assert.Equal(persian, Text(utf16, [0xFE, 0xFF, .. bigEndian]));
        Assert.Equal(persian, Text(utf16, [0xFF, 0xFE, .. littleEndian]));
        Assert.Equal(persian, Text(utf16, bigEndian));
        Assert.Equal(persian, Text(Octets("utf-16", 0), bigEndian));
        Assert.Equal(persian, Text([0x02, 0x03, 0xE8], bigEndian));
        Assert.Equal(persian, Text([0x02, 0x03, 0xF6], littleEndian));
    }

    [Fact]
    public void Text_in_a_code_page_is_decoded_when_the_runtime_has_it()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        Assert.Equal("سلام", Text([0x02, 0x08, 0xD0], Encoding.GetEncoding(1256).GetBytes("سلام")));
    }

    [Theory]
    [InlineData("x-unheard-of")]
    [InlineData("utf-7")]
    [InlineData("")]
    public void Text_in_an_unknown_charset_is_read_as_utf8(string charset) =>
        Assert.Equal("سلام\uFFFD", Text(Octets(charset, 0), [.. Encoding.UTF8.GetBytes("سلام"), 0xFF]));

    private static string Text(byte[] charset, byte[] data)
    {
        var part = DecodePart(Block(0x83, 0x81, charset), data);
        Assert.Equal("utf-8", part.Charset);
        return Encoding.UTF8.GetString(part.Data);
    }

    [Fact]
    public void Subject_in_utf16()
    {
        var pdu = Octets(RelativeNotification, 0x96, Block(0x02, 0x03, 0xF7, Encoding.BigEndianUnicode.GetBytes("سلام a"), 0));

        Assert.Equal("سلام a", Decode<MmsNotification>(pdu).Subject);
    }

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData("a..b.jpg", "a..b.jpg")]
    [InlineData("../../data/x.jpg", "x.jpg")]
    [InlineData(@"C:\Users\x.jpg", "x.jpg")]
    [InlineData("C:x.jpg", "x.jpg")]
    [InlineData("..C:D:..x.jpg", "x.jpg")]
    [InlineData("a\r\n\tb\u0085.jpg", "ab.jpg")]
    [InlineData("photo\u202Egpj.apk", "photogpj.apk")]
    [InlineData("\u2067می\u200Cروم\u2069.jpg", "می\u200Cروم.jpg")]
    [InlineData(".\u0001./x/.\u0001.", null)]
    [InlineData("..", null)]
    [InlineData("folder/", null)]
    [InlineData("C:", null)]
    [InlineData("  ", null)]
    public void Part_names_are_only_names(string sent, string? expected) =>
        Assert.Equal(expected, DecodePart(Octets(Block(0x9E, 0x85, sent, 0)), Jpeg).Name);

    [Fact]
    public void Send_request_is_written_octet_by_octet()
    {
        var pdu = MmsPdu.EncodeSend(new MmsSendRequest(
            "T-90",
            ["+98 912 000 0001", "sara@example.com"],
            "سلام",
            [
                new MmsPart("application/smil", "s.smil", "smil", Octets("<smil/>")),
                new MmsPart("text/plain", "t.txt", "t", Octets("سلام")),
                new MmsPart("image/jpeg", "عکس.jpg", "p1", Jpeg)
            ]));

        Assert.Equal(Octets(
            0x8C, 0x80,
            0x98, "T-90", 0,
            0x8D, 0x92,
            0x89, 0x01, 0x81,
            0x97, 0x19, 0xEA, "+989120000001/TYPE=PLMN", 0,
            0x97, 0x12, 0xEA, "sara@example.com", 0,
            0x96, 0x0B, 0xEA, 0x7F, "سلام", 0,
            0x84, 0x1B, 0xB3, 0x8A, "<smil>", 0, 0x89, "application/smil", 0,
            0x03,
            Part(Octets(Block("application/smil", 0, 0x85, "s.smil", 0), 0xC0, 0x22, "<smil>", 0, 0x8E, "s.smil", 0), Octets("<smil/>")),
            Part(Octets(Block(0x83, 0x85, "t.txt", 0, 0x81, 0xEA), 0xC0, 0x22, "<t>", 0, 0x8E, "t.txt", 0), Octets("سلام")),
            Part(Octets(Block(0x9E, 0x85, 0x7F, "عکس.jpg", 0), 0xC0, 0x22, "<p1>", 0, 0x8E, 0x7F, "عکس.jpg", 0), Jpeg)), pdu);
    }

    [Fact]
    public void Send_request_without_layout_is_mixed()
    {
        var pdu = MmsPdu.EncodeSend(new MmsSendRequest("T", ["09120000001"], null, [new MmsPart("image/png", null, null, [1])]));

        Assert.Equal(Octets(
            0x8C, 0x80, 0x98, "T", 0, 0x8D, 0x92, 0x89, 0x01, 0x81,
            0x97, 0x17, 0xEA, "09120000001/TYPE=PLMN", 0,
            0x84, 0xA3, 0x01, 0x02, 0x01, 0x01, 0xA0, 0x01), pdu);
    }

    // Where one form of a length ends and the next begins.
    [Fact]
    public void Lengths_are_written_in_the_shortest_form()
    {
        static byte[] Send(string? subject, int size) =>
            MmsPdu.EncodeSend(new MmsSendRequest("T", ["09120000001"], subject, [new MmsPart("image/png", null, null, new byte[size])]));
        static byte[] Expected(byte[] subject, byte[] length, int size) => Octets(
            0x8C, 0x80, 0x98, "T", 0, 0x8D, 0x92, 0x89, 0x01, 0x81, 0x97, 0x17, 0xEA, "09120000001/TYPE=PLMN", 0,
            subject, 0x84, 0xA3, 0x01, 0x02, length, 0x01, 0xA0, new byte[size]);

        var text = new string('a', 28);
        Assert.Equal(Expected(Octets(0x96, 0x1E, 0xEA, text, 0), [0x7F], 127), Send(text, 127));
        Assert.Equal(Expected(Octets(0x96, 0x1F, 0x1F, 0xEA, text, "a", 0), [0x81, 0x00], 128), Send(text + "a", 128));
        Assert.Equal(Expected([], [0xFF, 0x7F], 16_383), Send(null, 16_383));
        Assert.Equal(Expected([], [0x81, 0x80, 0x00], 16_384), Send(null, 16_384));
    }

    [Theory]
    [InlineData("سلام", "عکس تعطیلات ۱.jpg")]
    [InlineData("Hi 👋", "👋.jpg")]
    [InlineData("\"quoted\"", "plain name.jpg")]
    [InlineData("long سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام سلام", "یک نام بلند که از سی بایت بیشتر است.jpg")]
    public void What_is_sent_is_read_back(string subject, string name)
    {
        var big = new byte[300_000];
        new Random(1).NextBytes(big);
        var pdu = MmsPdu.EncodeSend(new MmsSendRequest("T", ["+989120000001", "+989120000002"], subject,
            [new MmsPart("text/plain", null, null, Encoding.Unicode.GetBytes("سلام"), "utf-16le"), new MmsPart("image/jpeg", name, null, big)]));
        // Both messages share their headers; only the type tells them apart.
        pdu[1] = 0x84;

        var message = Decode<MmsRetrieved>(pdu);

        Assert.Null(message.From);
        Assert.Equal(["+989120000001", "+989120000002"], message.To);
        Assert.Equal(subject, message.Subject);
        Assert.Equal("سلام", Encoding.UTF8.GetString(message.Parts[0].Data));
        Assert.Equal(name, message.Parts[1].Name);
        Assert.Equal(big, message.Parts[1].Data);
    }

    [Fact]
    public void Control_characters_cannot_end_a_text_early()
    {
        var pdu = MmsPdu.EncodeSend(new MmsSendRequest("T", ["+989120000001"], "a\0b", [new MmsPart("image/jpeg", "\na\0b.jpg", null, Jpeg)]));
        pdu[1] = 0x84;

        var message = Decode<MmsRetrieved>(pdu);

        Assert.Equal("a b", message.Subject);
        Assert.Equal("a b.jpg", Assert.Single(message.Parts).Name);
    }

    [Fact]
    public void Answers_to_the_carrier()
    {
        Assert.Equal(Octets(0x8C, 0x83, 0x98, "T-77", 0, 0x8D, 0x92, 0x95, 0x81), MmsPdu.EncodeNotifyResponse("T-77", retrieved: true));
        Assert.Equal(Octets(0x8C, 0x83, 0x98, "T-77", 0, 0x8D, 0x92, 0x95, 0x83), MmsPdu.EncodeNotifyResponse("T-77", retrieved: false));
        Assert.Equal(Octets(0x8C, 0x85, 0x98, "T-77", 0, 0x8D, 0x92), MmsPdu.EncodeAcknowledge("T-77"));
    }

    [Fact]
    public void Transaction_ids_go_back_octet_for_octet()
    {
        byte[][] ids = [[0x7F, 0xE9, 0x80, 0xFF], [0x41, 0xE9, 0x7F, 0x01], [0x7F, 0x41], [0x05, 0x41], [0x22, 0x20, 0x3C]];
        foreach (var id in ids)
        {
            var decoded = Decode<MmsNotification>(Octets(0x8C, 0x82, 0x98, id, 0, 0x83, "http://mmsc.example/a", 0)).TransactionId;

            Assert.Equal(Octets(0x8C, 0x85, 0x98, id, 0, 0x8D, 0x92), MmsPdu.EncodeAcknowledge(decoded));
        }
    }

    [Fact]
    public void Every_prefix_of_every_message_is_survived()
    {
        foreach (var fixture in Fixtures)
            for (var length = 0; length <= fixture.Length; length++)
                DecodeHostile(fixture[..length]);
    }

    [Fact]
    public void Every_replaced_octet_is_survived()
    {
        foreach (var fixture in Fixtures)
            for (var i = 0; i < fixture.Length; i++)
                foreach (var octet in new byte[] { 0x00, 0x1F, 0x7F, 0x80, 0xFF })
                {
                    var changed = fixture.ToArray();
                    changed[i] = octet;
                    DecodeHostile(changed);
                }
    }

    [Fact]
    public void Random_octets_are_survived()
    {
        var random = new Random(20261224);
        for (var i = 0; i < 20_000; i++)
        {
            var pdu = new byte[random.Next(0, 400)];
            random.NextBytes(pdu);
            // Half of them get past the first header, the other half test that nothing depends on it.
            if (i % 2 == 0 && pdu.Length > 1)
                (pdu[0], pdu[1]) = (0x8C, (byte)(0x81 + random.Next(0, 6)));
            DecodeHostile(pdu);
        }
    }

    public static TheoryData<byte[]> FalseLengths => new()
    {
        // The number of parts: 2^31, one past the limit, and a uintvar of six octets.
        Octets(RetrievedHeaders, 0x84, 0xA3, 0x88, 0x80, 0x80, 0x80, 0x00),
        Octets(RetrievedHeaders, 0x84, 0xA3, 0x65, Enumerable.Repeat(Part([0x83], [0x41]), 101).SelectMany(p => p).ToArray()),
        Octets(RetrievedHeaders, 0x84, 0xA3, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01, Part([0x83], [0x41])),
        // Headers and data of a part past the end, by one and by 2 GB.
        Octets(RetrievedHeaders, 0x84, 0xA3, 0x01, 0x01, 0x03, 0x83, "ab"),
        Octets(RetrievedHeaders, 0x84, 0xA3, 0x01, 0x04, 0x00, 0x83, "ab"),
        Octets(RetrievedHeaders, 0x84, 0xA3, 0x01, 0x01, 0x87, 0xFF, 0xFF, 0xFF, 0x7F, 0x83, "ab"),
        Octets(RetrievedHeaders, 0x84, 0xA3, 0x01, 0x87, 0xFF, 0xFF, 0xFF, 0x7F, 0x01, 0x83, "ab"),
        // Value-length past the end, short and long.
        Octets(0x8C, 0x82, 0x98, "T", 0, 0x83, "http://mmsc.example/a", 0, 0x89, 0x1E, 0x80, "+98", 0),
        Octets(0x8C, 0x82, 0x98, "T", 0, 0x83, "http://mmsc.example/a", 0, 0x96, 0x1F, 0x87, 0xFF, 0xFF, 0xFF, 0x7F, 0xEA, "Hi", 0),
        Octets(0x8C, 0x82, 0x98, "T", 0, 0x83, "http://mmsc.example/a", 0, 0x8E, 0x1E, 0x01)
    };

    [Theory]
    [MemberData(nameof(FalseLengths))]
    public void A_length_that_is_not_there_is_nothing(byte[] pdu) => Assert.Null(DecodeHostile(pdu));

    [Fact]
    public void Too_much_is_nothing()
    {
        Assert.Null(DecodeHostile(Octets(RetrievedHeaders, 0x84, 0x9E, new byte[MmsPdu.MaxPduBytes])));

        // Millions of recipients of one letter each would take many times the message's size in memory.
        var crowd = Enumerable.Repeat(new byte[] { 0x97, 0x41, 0x00 }, 1_000_000).SelectMany(p => p).ToArray();
        Assert.Null(DecodeHostile(Octets(0x8C, 0x84, crowd, 0x84, 0x83, "Hello")));

        // The same with the parameters of parts, each part within the limit.
        var parameters = Part(Block(0x9E, Enumerable.Repeat(new byte[] { 0x81, 0x84 }, 8_000).SelectMany(p => p).ToArray()), [0x41]);
        Assert.Null(DecodeHostile(Octets(RetrievedHeaders, 0x84, 0xA3, 100, Enumerable.Repeat(parameters, 100).SelectMany(p => p).ToArray())));

        // A hundred parts in each of two inner multiparts.
        var many = Part([0xA3], Octets(100, Enumerable.Repeat(Part([0x83], [0x41]), 100).SelectMany(p => p).ToArray()));
        Assert.Null(DecodeHostile(Octets(RetrievedHeaders, 0x84, 0xA3, 0x02, many, many)));
    }

    [Fact]
    public void Multiparts_without_end_do_not_run_the_stack_out()
    {
        var body = Octets("Hello");
        for (var i = 0; i < 20_000; i++)
            body = Octets(0x01, Part([0xA3], body));

        Assert.Single(Assert.IsType<MmsRetrieved>(DecodeHostile(Octets(RetrievedHeaders, 0x84, 0xA3, body))).Parts);
    }

    private static MmsMessage? DecodeHostile(byte[] pdu)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var message = MmsPdu.Decode(pdu, NowMs);
        // Headers cost a string each but are capped as a whole; the rest is one failure's stack trace.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4L * pdu.Length + Math.Min(100L * pdu.Length, 4 << 20) + 64 * 1024);
        return message;
    }
}
