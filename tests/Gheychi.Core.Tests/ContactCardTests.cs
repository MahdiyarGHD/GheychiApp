using System.Text;
using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public class ContactCardTests
{
    private const string Marker = "\U0001F464 ";

    private static string Card(params string[] lines) =>
        "BEGIN:VCARD\r\n" + string.Join("\r\n", lines) + "\r\nEND:VCARD\r\n";

    private static void AssertCard(ContactCard? card, string name, params string[] numbers)
    {
        Assert.NotNull(card);
        Assert.Equal(name, card.Name);
        Assert.Equal(numbers, card.Numbers);
    }

    [Fact]
    public void ToSmsText_IsMarkerNameAndOneNumberPerLine()
    {
        var card = new ContactCard("Sara Sample", ["+989120000001", "021 0000 0002"]);

        Assert.Equal("\U0001F464 Sara Sample\n+989120000001\n021 0000 0002", card.ToSmsText());
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void FromSmsText_ReadsNameAndNumbers(string lineBreak)
    {
        var body = string.Join(lineBreak, Marker + "سارا نمونه", "+98 912 000 0001", "021-0000-0002", "");

        AssertCard(ContactCard.FromSmsText(body), "سارا نمونه", "+98 912 000 0001", "021-0000-0002");
    }

    [Theory]
    [InlineData("۰۹۱۲۰۰۰۰۰۰۱", "09120000001")]
    [InlineData("٠٩١٢٠٠٠٠٠٠١", "09120000001")]
    [InlineData("\u202A+98 912 000 0001\u202C", "+98 912 000 0001")]
    [InlineData("\u200E09120000001", "09120000001")]
    [InlineData("(+98)\u00A0912 000 0001", "+98 912 000 0001")]
    [InlineData("\u202A +98 912 000 0001 ", "+98 912 000 0001")]
    [InlineData("110", "110")]
    [InlineData("123456789012345", "123456789012345")]
    public void FromSmsText_CleansNumbers(string written, string expected) =>
        AssertCard(ContactCard.FromSmsText(Marker + "Sara\n" + written), "Sara", expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Sara\n09120000001")]
    [InlineData("\U0001F464Sara\n09120000001")]
    [InlineData("\U0001F464 ")]
    [InlineData("\U0001F464 Sara")]
    [InlineData("\U0001F464 Sara\n")]
    [InlineData("\U0001F464 Sara\n\n09120000001")]
    [InlineData("\U0001F464 Sara\n09120000001\nsee you")]
    [InlineData("\U0001F464 Sara\n12")]
    [InlineData("\U0001F464 Sara\n1234567890123456")]
    [InlineData("\U0001F464 Sara\n09120000001 home")]
    [InlineData("\U0001F464 Sara\n*21*09120000001#")]
    [InlineData("\U0001F464 Sara\n0912+0000001")]
    [InlineData("\U0001F464 Sara\n-+989120000001")]
    [InlineData("\U0001F464 Sara\n12:30:45")]
    [InlineData("\U0001F464 Sara\n1405/10/03")]
    [InlineData("\U0001F464 Sara\n-150000")]
    [InlineData(" \U0001F464 Sara\n09120000001")]
    public void FromSmsText_AnythingElseIsAnOrdinaryMessage(string? body) =>
        Assert.Null(ContactCard.FromSmsText(body));

    // The chat shows the card in place of the text, so what the card has no room for would be lost.
    [Fact]
    public void FromSmsText_IsNoCardWhenPartOfTheTextWouldNotShow()
    {
        var sentence = new string('a', ContactCard.MaxNameLength + 1);
        var numbers = Enumerable.Repeat("09120000001", ContactCard.MaxNumbers + 1);

        Assert.Null(ContactCard.FromSmsText(Marker + sentence + "\n09120000001"));
        Assert.Null(ContactCard.FromSmsText(Marker + "Sara\n" + string.Join('\n', numbers)));
    }

    [Fact]
    public void FromVCard_QuotedPrintablePersianNameOverSoftLineBreaks()
    {
        var text = Card(
            "VERSION:2.1",
            "N;ENCODING=QUOTED-PRINTABLE;CHARSET=UTF-8:=D9=86=D9=85;=D8=B3;;;",
            "FN;ENCODING=QUOTED-PRINTABLE;CHARSET=UTF-8:=D8=B3=D8=A7=D8=B1=D8=A7=20=",
            "=D9=86=D9=85=D9=88=D9=",
            "=86=D9=87",
            "TEL;CELL;PREF:+989120000001");

        AssertCard(ContactCard.FromVCard(text), "سارا نمونه", "+989120000001");
        AssertCard(ContactCard.FromVCard(Encoding.UTF8.GetBytes(text)), "سارا نمونه", "+989120000001");
    }

    // The part of a note after a soft line break can look like a property of its own.
    [Fact]
    public void FromVCard_QuotedPrintableNoteIsNotReadAsProperties()
    {
        var text = Card("VERSION:2.1", "NOTE;QUOTED-PRINTABLE:old number=", "TEL:09120000009", "FN:Sara", "TEL:09120000001");

        AssertCard(ContactCard.FromVCard(text), "Sara", "09120000001");
    }

    [Fact]
    public void FromVCard_UnfoldsLines()
    {
        var text = Card("VERSION:3.0", "FN:Sara Sam", " ple the", "\t First", "TEL;TYPE=CELL,", " VOICE:+98912", " 0000001");

        AssertCard(ContactCard.FromVCard(text), "Sara Sample the First", "+989120000001");
    }

    [Theory]
    [InlineData("TEL;VALUE=uri;TYPE=\"voice,cell\":tel:+98-912-000-0001", "+98-912-000-0001")]
    [InlineData("TEL;VALUE=uri:tel:+989120000001;ext=12", "+989120000001")]
    [InlineData("TEL;X-LABEL=\"a:b\":+989120000001", "+989120000001")]
    [InlineData("item1.TEL;waid=989120000001:+98 912 000 0001", "+98 912 000 0001")]
    [InlineData("tel;type=pref:۰۹۱۲۰۰۰۰۰۰۱", "09120000001")]
    [InlineData("TEL:02100000002\\,12", "02100000002")]
    [InlineData("TEL:02100000002\\;12", "02100000002")]
    [InlineData("TEL;WORK:02100000002p12", "02100000002")]
    [InlineData("TEL:+98 21 0000 0002 ext. 12", "+98 21 0000 0002")]
    [InlineData("TEL:+98 (0)21 0000 0002", "+98 21 0000 0002")]
    [InlineData("TEL:\u202D+98 (912) 000\u20110001\u202C", "+98 912 000-0001")]
    [InlineData("TEL:030/1234567", "030 1234567")]
    [InlineData("TEL;ENCODING=QUOTED-PRINTABLE:=2B989120000001", "+989120000001")]
    public void FromVCard_ReadsNumbersHoweverTheyAreWritten(string line, string expected) =>
        AssertCard(ContactCard.FromVCard(Card("VERSION:4.0", "FN:Sara", line)), "Sara", expected);

    [Fact]
    public void FromVCard_SkipsNumbersThatAreNone()
    {
        var text = Card("FN:Sara", "TEL:*21*09120000001#", "TEL:", "TEL;VALUE=uri:sip:sara@example.com", "TEL:1-800-000-PLANT", "TEL:09120000001");

        AssertCard(ContactCard.FromVCard(text), "Sara", "09120000001");
    }

    [Theory]
    [InlineData("Sara S.", "N:Sample;Sara;;;", "FN:Sara S.", "ORG:Example Co")]
    [InlineData("Sara Sample", "N:Sample;Sara;Middle;Dr.;", "FN: ", "ORG:Example Co")]
    [InlineData("Sara", "N:;Sara;;;")]
    [InlineData("Sample", "N:Sample")]
    [InlineData("Example Co", "N:;;;;", "ORG:Example Co;Sales")]
    [InlineData("Sara", "item1.FN:Sara")]
    [InlineData("", "NOTE:Sara")]
    public void FromVCard_TakesFullNameThenNameThenOrganization(string expected, params string[] lines) =>
        AssertCard(ContactCard.FromVCard(Card([.. lines, "TEL:09120000001"])), expected, "09120000001");

    [Theory]
    [InlineData("FN:Sample\\, Sara\\; Ltd\\nTehran", "Sample, Sara; Ltd Tehran")]
    [InlineData("FN:a\\\\nb", "a\\nb")]
    [InlineData("FN:Sara; Sample", "Sara; Sample")]
    [InlineData("N:Sam\\;ple;Sa\\,ra", "Sa,ra Sam;ple")]
    [InlineData("FN:Sara\\", "Sara\\")]
    [InlineData("N;QUOTED-PRINTABLE:Sam=3Bple;Sara", "Sara Sam;ple")]
    [InlineData("FN;QUOTED-PRINTABLE:Sara=0D=0ASample=00=3", "Sara Sample =3")]
    [InlineData("FN:Sara\u0007\u2028Sample\u0085", "Sara Sample")]
    [InlineData("FN:\u202Esara\u202C \u2066Sample\u2069", "sara Sample")]
    [InlineData("FN:می\u200Cنا", "می\u200Cنا")]
    public void FromVCard_CleansNames(string line, string expected) =>
        AssertCard(ContactCard.FromVCard(Card(line)), expected);

    [Fact]
    public void FromVCard_IgnoresPhoto()
    {
        var text = Card(
            "FN:Sara",
            "PHOTO;ENCODING=BASE64;JPEG:/9j/4AAQSkZJRgABAQAAAQABAAD=",
            " TEL:09120000009",
            "AAAA//8=",
            "",
            "TEL:09120000001");

        AssertCard(ContactCard.FromVCard(text), "Sara", "09120000001");
    }

    // Old Nokia phones: bare line feeds and picture lines without an indent. The end can be lost on the way.
    [Fact]
    public void FromVCard_ReadsBareLineFeedsWithoutAnEnd()
    {
        const string text = "BEGIN:VCARD\nVERSION:2.1\nN:Sample;Sara\nPHOTO;ENCODING=BASE64;TYPE=JPEG:\n/9j/4AAQ\nSkZJRg==\n\nTEL;VOICE;CELL:+989120000001";

        AssertCard(ContactCard.FromVCard(text), "Sara Sample", "+989120000001");
    }

    [Fact]
    public void FromVCard_TakesFirstCardWithNameOrNumber()
    {
        var text = Card("NOTE:nothing here") + Card("FN:Sara", "TEL:09120000001") + Card("FN:Omid", "TEL:09120000002");

        AssertCard(ContactCard.FromVCard(text), "Sara", "09120000001");
    }

    [Fact]
    public void FromVCard_LeavesOutTheCardOfAnAgent()
    {
        var text = Card("AGENT:", "BEGIN:VCARD", "FN:Omid", "TEL:09120000002", "END:VCARD", "FN:Sara", "TEL:09120000001");

        AssertCard(ContactCard.FromVCard(text), "Sara", "09120000001");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Sara 09120000001")]
    [InlineData("FN:Sara\r\nTEL:09120000001")]
    [InlineData("END:VCARD\r\nEND:VCARD")]
    [InlineData("BEGIN:VCARD\r\nVERSION:3.0\r\nEND:VCARD\r\n")]
    public void FromVCard_NullWhenThereIsNoContact(string? text) =>
        Assert.Null(ContactCard.FromVCard(text));

    [Fact]
    public void FromVCard_BytesAreUtf8UnlessThePropertyNamesACharset()
    {
        var utf8 = Encoding.UTF8.GetBytes("\uFEFF" + Card("FN:مریم نمونه", "TEL:۰۹۱۲۰۰۰۰۰۰۱"));
        var latin1 = Encoding.Latin1.GetBytes(Card("VERSION:2.1", "FN;CHARSET=ISO-8859-1:Zoë", "TEL:09120000001"));
        var quoted = Encoding.ASCII.GetBytes(Card("FN;CHARSET=ISO-8859-1;ENCODING=QUOTED-PRINTABLE:Zo=EB"));
        var unknown = Encoding.UTF8.GetBytes(Card("FN;CHARSET=x-none:Zoë"));
        var refused = Encoding.UTF8.GetBytes(Card("FN;CHARSET=UTF-7:Zoë"));

        AssertCard(ContactCard.FromVCard(utf8), "مریم نمونه", "09120000001");
        AssertCard(ContactCard.FromVCard(latin1), "Zoë", "09120000001");
        AssertCard(ContactCard.FromVCard(quoted), "Zoë");
        AssertCard(ContactCard.FromVCard(unknown), "Zoë");
        AssertCard(ContactCard.FromVCard(refused), "Zoë");
    }

    [Fact]
    public void FromVCard_BytesCanBeUtf16()
    {
        var text = "\uFEFF" + Card("FN:سارا نمونه", "TEL:09120000001");

        AssertCard(ContactCard.FromVCard(Encoding.Unicode.GetBytes(text)), "سارا نمونه", "09120000001");
        AssertCard(ContactCard.FromVCard(Encoding.BigEndianUnicode.GetBytes(text)), "سارا نمونه", "09120000001");
    }

    // Text that was already decoded must not be decoded a second time.
    [Fact]
    public void FromVCard_CharsetOfDecodedTextCountsForQuotedPrintableOnly()
    {
        AssertCard(ContactCard.FromVCard("\uFEFF" + Card("FN;CHARSET=ISO-8859-1:سارا")), "سارا");
        AssertCard(ContactCard.FromVCard(Card("FN;CHARSET=ISO-8859-1;QUOTED-PRINTABLE:Zo=EB")), "Zoë");
    }

    [Fact]
    public void ToVCard_IsVersion3WithEscapedName()
    {
        var card = new ContactCard("Sample, Sara; \\o/", ["+989120000001"]);

        Assert.Equal(
            "BEGIN:VCARD\r\nVERSION:3.0\r\nN:;Sample\\, Sara\\; \\\\o/;;;\r\nFN:Sample\\, Sara\\; \\\\o/\r\nTEL:+989120000001\r\nEND:VCARD\r\n",
            card.ToVCard());
    }

    [Fact]
    public void ToVCard_FoldsAt75OctetsBetweenCharacters()
    {
        var name = string.Concat(Enumerable.Repeat("س\U0001F600a", 25));
        var text = new ContactCard(name, []).ToVCard();

        var lines = text.Split("\r\n");
        Assert.Contains(lines, line => line.StartsWith(' '));
        Assert.All(lines, line => Assert.InRange(Encoding.UTF8.GetByteCount(line), 0, 75));
        Assert.DoesNotContain('\uFFFD', Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)));
        AssertCard(ContactCard.FromVCard(text), name);
    }

    [Theory]
    [InlineData("سارا نمونه")]
    [InlineData("Sample, Sara; \\n \\\\ \\, end\\")]
    [InlineData("Sara \U0001F469\u200D\U0001F680 \U0001F44D\U0001F3FD")]
    [InlineData("a:b=c \"d\" =41")]
    [InlineData("\U0001F464 Sara")]
    [InlineData("")]
    public void BothFormsComeBackEqual(string name)
    {
        string[] numbers = ["+98 912 000 0001", "02100000002"];
        var card = new ContactCard(name, numbers);

        AssertCard(ContactCard.FromSmsText(card.ToSmsText()), name, numbers);
        AssertCard(ContactCard.FromVCard(card.ToVCard()), name, numbers);
        AssertCard(ContactCard.FromVCard(Encoding.UTF8.GetBytes(card.ToVCard())), name, numbers);
    }

    // A name from the address book can hold a line break; in either form it would add a line of the name's choosing.
    [Fact]
    public void WritingKeepsNameAndNumbersOnTheirOwnLines()
    {
        var card = new ContactCard("Sara\r\nTEL:09120000009", ["۰۹۱۲۰۰۰۰۰۰۱", " ", "*555\n#"]);

        Assert.Equal("\U0001F464 Sara TEL:09120000009\n09120000001\n*555 #", card.ToSmsText());
        AssertCard(ContactCard.FromVCard(card.ToVCard()), "Sara TEL:09120000009", "09120000001");
    }

    [Fact]
    public void LimitsHoldInBothForms()
    {
        var numbers = Enumerable.Range(0, 30).Select(i => $"0912000{i:0000}").ToArray();
        var card = new ContactCard(new string('a', ContactCard.MaxNameLength - 1) + "\U0001F600", numbers);
        var kept = new string('a', ContactCard.MaxNameLength - 1);
        var first = numbers[..ContactCard.MaxNumbers];

        AssertCard(ContactCard.FromSmsText(card.ToSmsText()), kept, first);
        AssertCard(ContactCard.FromVCard(card.ToVCard()), kept, first);
        AssertCard(ContactCard.FromVCard(Card([.. numbers.Select(n => "TEL:" + n), "FN:" + card.Name])), kept, first);
    }

    [Theory]
    [InlineData("a")]
    [InlineData(" ")]
    [InlineData(";")]
    [InlineData("\\")]
    [InlineData("\"")]
    [InlineData("=")]
    [InlineData("\u202E")]
    [InlineData("1")]
    [InlineData("\r\n ")]
    [InlineData("=\r\n")]
    [InlineData("BEGIN:VCARD\n")]
    [InlineData("\nTEL;CHARSET=x;QUOTED-PRINTABLE:1")]
    public void FromVCard_HugeInputStaysWithinLimits(string unit)
    {
        var filler = string.Concat(Enumerable.Repeat(unit, ContactCard.MaxVCardChars / unit.Length));

        foreach (var start in new[] { "", "FN:", "N:", "TEL:", "PHOTO:", "FN;QUOTED-PRINTABLE:", "FN;" })
        {
            var text = "BEGIN:VCARD\r\nTEL:09120000001\r\nVERSION:3.0\r\n" + start + filler;
            foreach (var card in new[] { ContactCard.FromVCard(text), ContactCard.FromVCard(Encoding.UTF8.GetBytes(text)) })
            {
                Assert.NotNull(card);
                Assert.InRange(card.Name.Length, 0, ContactCard.MaxNameLength);
                Assert.Equal(["09120000001"], card.Numbers);
            }
        }
    }

    // .NET answers an unknown name with an exception, and thousands of those take a phone seconds.
    [Fact]
    public void FromVCard_AsksOnlyOnceForACharsetNobodyKnows()
    {
        var asked = 0;
        void Count(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) =>
            asked += e.Exception is ArgumentException && e.Exception.Message.Contains("no-such-charset", StringComparison.Ordinal) ? 1 : 0;

        AppDomain.CurrentDomain.FirstChanceException += Count;
        try
        {
            var lines = string.Concat(Enumerable.Range(0, 1000).Select(i => $"FN;CHARSET=no-such-charset{i}:\r\nTEL;CHARSET=no-such-charset{i}:0912000{i:0000}\r\n"));
            var card = ContactCard.FromVCard(Encoding.UTF8.GetBytes("BEGIN:VCARD\r\n" + lines + "N;CHARSET=no-such-charset:سارا\r\nEND:VCARD"));

            Assert.Equal("سارا", card!.Name);
            Assert.Equal(ContactCard.MaxNumbers, card.Numbers.Count);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Count;
        }

        Assert.Equal(1, asked);
    }

    // Half a number is someone else's number.
    [Fact]
    public void FromVCard_DropsThePropertyTheSizeLimitCuts()
    {
        const string start = "BEGIN:VCARD\r\nFN:Sara\r\nPHOTO:";
        const string end = "\r\nTEL:0912000\r\n 0001\r\nEND:VCARD\r\n";

        for (var over = 1; over <= end.Length; over++)
        {
            var photo = new string('A', ContactCard.MaxVCardChars - start.Length - end.Length + over);
            var card = ContactCard.FromVCard(start + photo + end);

            Assert.NotNull(card);
            Assert.Equal("Sara", card.Name);
            Assert.All(card.Numbers, number => Assert.Equal("09120000001", number));
        }
    }

    [Fact]
    public void RandomInputNeverThrows()
    {
        var random = new Random(7);
        string[] pieces =
        [
            "BEGIN:VCARD", "END:VCARD", "FN", "N", "TEL", "ORG", "PHOTO", ":", ";", ";CHARSET=", "utf-16", "utf-8", "QUOTED-PRINTABLE",
            "=", "=D8", "=3", "\\", "\"", ",", "\r\n", "\n", "\r", " ", "tel:", "0912", "+", "\U0001F464 ", "\uD83D", "\u202E", "\0", "س"
        ];

        for (var i = 0; i < 20_000; i++)
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(40)).Select(_ => pieces[random.Next(pieces.Length)]));
            var bytes = new byte[random.Next(200)];
            random.NextBytes(bytes);

            ContactCard.FromSmsText(text);
            ContactCard.FromSmsText(Marker + text);
            ContactCard.FromVCard(text);
            ContactCard.FromVCard("BEGIN:VCARD\n" + text);
            ContactCard.FromVCard(Encoding.UTF8.GetBytes("BEGIN:VCARD\n" + text));
            ContactCard.FromVCard([.. "BEGIN:VCARD\nFN:"u8, .. bytes]);
            ContactCard.FromVCard(bytes);
        }
    }

    [Fact]
    public void AllFromVCard_LeavesNobodyAndNoNumberOut()
    {
        var many = string.Concat(Enumerable.Range(0, 12).Select(i => $"TEL:0912000{i:0000}\r\n"));
        var file = "BEGIN:VCARD\r\nFN:Ali\r\nTEL:09121112233\r\nEND:VCARD\r\n"
            + "BEGIN:VCARD\r\nPHOTO;ENCODING=b:" + new string('A', ContactCard.MaxVCardChars) + "\r\nFN:سارا\r\n" + many + "END:VCARD\r\n"
            + "BEGIN:VCARD\r\nEND:VCARD\r\n"
            + "BEGIN:VCARD\r\nFN:Balance\r\nTEL:*555#\r\nEND:VCARD\r\n";

        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
        {
            var cards = ContactCard.AllFromVCard([.. encoding.Preamble, .. encoding.GetBytes(file)]);

            Assert.Equal(["Ali", "سارا", "سارا", "Balance"], cards.Select(c => c.Name));
            Assert.Equal([1, 10, 2, 1], cards.Select(c => c.Numbers.Count));
            Assert.Equal("*555#", cards[^1].Numbers[0]);
        }
    }

    [Fact]
    public void AllFromVCard_OfItsOwnCard_SendsTheSameText()
    {
        var card = new ContactCard("Bank; Mellat, \\", ["*555#", "+98 912 111 2233"]);

        Assert.Equal(card.ToSmsText(), Assert.Single(ContactCard.AllFromVCard(Encoding.UTF8.GetBytes(card.ToVCard()))).ToSmsText());
    }

    [Fact]
    public void AllFromVCard_NoCard_IsEmpty()
    {
        Assert.Empty(ContactCard.AllFromVCard([]));
        Assert.Empty(ContactCard.AllFromVCard("hello\r\n"u8));
    }
}
