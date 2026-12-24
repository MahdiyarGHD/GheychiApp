using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gheychi.Core.Services;

namespace Gheychi.Core.Mms;

/// <summary>
/// A contact sent in a message, as readable text by SMS or as a vCard by MMS. What is read comes from a stranger, so
/// names and numbers are cleaned and cut to the limits here.
/// </summary>
/// <param name="Name">Empty when the contact has only a number.</param>
public sealed partial record ContactCard(string Name, IReadOnlyList<string> Numbers)
{
    public const int MaxNumbers = 10;
    public const int MaxNameLength = 100;
    public const int MaxVCardChars = 256 * 1024;

    // Without it, a normal message that ends in a number would pass for a contact.
    private const string SmsMarker = "\U0001F464 ";

    private const int MinDigits = 3;
    private const int MaxDigits = 15;
    private const int MaxWrittenNumberLength = 64;
    private const int FoldOctets = 75;

    private static readonly string[] UsedProperties = ["BEGIN", "END", "FN", "N", "ORG", "TEL"];

    // A code such as *555# is no phone number, but it is what the user picked, so it is sent as it is.
    private IEnumerable<string> NumbersToSend =>
        Numbers.Select(n => CleanNumber(n) ?? CleanText(n)).Where(n => n.Length > 0).Take(MaxNumbers);

    /// <summary>U+1F464, a space and the name, then one number per line.</summary>
    public string ToSmsText() => SmsMarker + string.Join('\n', NumbersToSend.Prepend(CleanText(Name)));

    /// <summary>Null unless the text has the form <see cref="ToSmsText"/> writes: the marker and a name, then only numbers.</summary>
    public static ContactCard? FromSmsText(string? body)
    {
        if (body is null || !body.StartsWith(SmsMarker, StringComparison.Ordinal))
            return null;

        var lines = body[SmsMarker.Length..].TrimEnd().Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        // The card is shown in place of the text, so text that a card would cut stays a message.
        if (lines[0].Length > MaxNameLength || lines.Length > MaxNumbers + 1)
            return null;

        var numbers = new List<string>();
        foreach (var line in lines.Skip(1))
        {
            // "1405/10/03" is a date; the numbers written here have no slash.
            if (line.Contains('/') || CleanNumber(line) is not { } number)
                return null;
            numbers.Add(number);
        }
        return numbers.Count > 0 ? new ContactCard(CleanText(lines[0]), numbers) : null;
    }

    /// <summary>Version 3.0, which every phone reads.</summary>
    public string ToVCard()
    {
        var name = CleanText(Name).Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,");
        var card = new StringBuilder("BEGIN:VCARD\r\nVERSION:3.0\r\n");
        AppendFolded(card, $"N:;{name};;;");
        AppendFolded(card, "FN:" + name);
        foreach (var number in NumbersToSend)
            AppendFolded(card, "TEL:" + number);
        return card.Append("END:VCARD\r\n").ToString();
    }

    /// <summary>The first card in the text that has a name or a number; null when there is none.</summary>
    public static ContactCard? FromVCard(string? text)
    {
        var left = text.AsSpan().TrimStart('\uFEFF');
        return Read(ref left, isBytes: false);
    }

    /// <summary>The same for a file as it arrived: UTF-8, UTF-16 with a byte order mark, or the charset a property names.</summary>
    public static ContactCard? FromVCard(ReadOnlySpan<byte> bytes)
    {
        foreach (var utf16 in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            // The mark and one char more than the limit, which shows that the text was cut.
            if (bytes.StartsWith(utf16.Preamble))
                return FromVCard(utf16.GetString(bytes[..Math.Min(bytes.Length, 2 * (MaxVCardChars + 2))]));
        }
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];
        // One char per byte, because each property can have its own charset. One more than the limit shows it was cut.
        ReadOnlySpan<char> left = Encoding.Latin1.GetString(bytes[..Math.Min(bytes.Length, MaxVCardChars + 1)]);
        return Read(ref left, isBytes: true);
    }

    /// <summary>
    /// All contacts of a file the user picked to send, with every number and code in them: a contact with more numbers than
    /// a card takes becomes several cards. Empty when there is none.
    /// </summary>
    public static List<ContactCard> AllFromVCard(ReadOnlySpan<byte> bytes)
    {
        var utf16 = bytes.StartsWith(Encoding.Unicode.Preamble) ? Encoding.Unicode
            : bytes.StartsWith(Encoding.BigEndianUnicode.Preamble) ? Encoding.BigEndianUnicode
            : null;
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            bytes = bytes[Encoding.UTF8.Preamble.Length..];

        ReadOnlySpan<char> left = (utf16 ?? Encoding.Latin1).GetString(bytes);
        left = utf16 is null ? left : left.TrimStart('\uFEFF');
        var cards = new List<ContactCard>();
        while (Read(ref left, isBytes: utf16 is null, isPicked: true) is { } card)
        {
            if (card.Numbers.Count == 0)
                cards.Add(card);
            cards.AddRange(card.Numbers.Chunk(MaxNumbers).Select(numbers => card with { Numbers = numbers }));
        }

        return cards;
    }

    /// <summary>Reads one card and takes it off the text.</summary>
    /// <param name="isPicked">From the user, not from a stranger: nothing is cut.</param>
    private static ContactCard? Read(ref ReadOnlySpan<char> text, bool isBytes, bool isPicked = false)
    {
        var isCut = !isPicked && text.Length > MaxVCardChars;
        if (isCut)
            text = text[..MaxVCardChars];

        string fullName = "", name = "", organization = "";
        var numbers = new List<string>();
        var hasUnknownCharset = false;
        var depth = 0;
        while (!text.IsEmpty)
        {
            var line = TakeProperty(ref text);
            // The rest of this one is past the limit, and half a number is someone else's number.
            if (isCut && text.IsEmpty)
                break;

            var colon = ValueColon(line);
            if (colon < 0)
                continue;

            var property = UsedProperty(line);
            if (property == "BEGIN")
                depth++;
            else if (property == "END" && depth > 0 && --depth == 0 && Result() is { } card)
                return card;
            // Deeper is the card of an assistant (AGENT), not of the contact.
            if (depth != 1 || property is "BEGIN" or "END" || (property == "TEL" && numbers.Count == MaxNumbers && !isPicked))
                continue;

            var parameters = line.AsSpan(0, colon);
            var isQuoted = IsQuotedPrintable(parameters);
            // A name .NET does not know costs an exception, and a stranger can write one on every line.
            var charset = hasUnknownCharset ? null : Charset(parameters);
            hasUnknownCharset = charset is null;
            charset ??= Encoding.UTF8;
            // Split first: a quoted =3B is a semicolon of the name, not the end of a field.
            var fields = Fields(line[(colon + 1)..]).ConvertAll(f => Decode(f, charset, isQuoted, isBytes));
            if (property == "FN" && fullName.Length == 0)
                fullName = CleanText(string.Join(';', fields));
            else if (property == "N" && name.Length == 0)
                name = CleanText(fields.Count > 1 ? $"{fields[1].Trim()} {fields[0]}" : fields[0]);
            else if (property == "ORG" && organization.Length == 0)
                organization = CleanText(fields[0]);
            else if (property == "TEL" && (ReadNumber(fields[0]) ?? (isPicked ? CleanText(fields[0]) : null)) is { Length: > 0 } number)
                numbers.Add(number);
        }
        return Result();

        ContactCard? Result()
        {
            var shown = fullName.Length > 0 ? fullName : name.Length > 0 ? name : organization;
            return shown.Length > 0 || numbers.Count > 0 ? new ContactCard(shown, numbers) : null;
        }
    }

    /// <summary>
    /// Takes one property with its continuation lines joined. One the card does not use, such as a photo, comes back
    /// empty and is never copied.
    /// </summary>
    private static string TakeProperty(ref ReadOnlySpan<char> text)
    {
        var part = TakeLine(ref text);
        var isQuoted = IsQuotedPrintable(part[..Math.Max(0, ValueColon(part))]);
        var joined = UsedProperty(part).Length > 0 ? new StringBuilder().Append(part) : null;
        while (!text.IsEmpty)
        {
            if (isQuoted && part.EndsWith("="))
            {
                if (joined is not null)
                    joined.Length--;
                part = TakeLine(ref text);
            }
            else if (text[0] is ' ' or '\t')
            {
                part = TakeLine(ref text)[1..];
            }
            else
            {
                break;
            }
            joined?.Append(part);
        }
        return joined?.ToString() ?? "";
    }

    // Not EnumerateLines: it also breaks at U+0085, which is the second byte of a Persian letter while the text is still bytes.
    private static ReadOnlySpan<char> TakeLine(ref ReadOnlySpan<char> text)
    {
        var end = text.IndexOfAny('\r', '\n');
        var line = end < 0 ? text : text[..end];
        text = end < 0 ? default : text[(end + (text[end..].StartsWith("\r\n") ? 2 : 1))..];
        return line;
    }

    /// <summary>The property's name without its group ("item1.TEL"); empty for one the card does not use.</summary>
    private static string UsedProperty(ReadOnlySpan<char> line)
    {
        var name = line[..Math.Max(0, line.IndexOfAny(';', ':'))];
        name = name[(name.LastIndexOf('.') + 1)..];
        foreach (var used in UsedProperties)
        {
            if (name.Equals(used, StringComparison.OrdinalIgnoreCase))
                return used;
        }
        return "";
    }

    /// <summary>Where the value starts: a quoted parameter can hold a colon too.</summary>
    private static int ValueColon(ReadOnlySpan<char> line)
    {
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
                inQuotes = !inQuotes;
            else if (line[i] == ':' && !inQuotes)
                return i;
        }
        return -1;
    }

    private static bool IsQuotedPrintable(ReadOnlySpan<char> parameters) =>
        parameters.Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);

    private static string Decode(string value, Encoding charset, bool isQuoted, bool isBytes)
    {
        if (!isQuoted && !isBytes)
            return value;

        var bytes = (isBytes ? Encoding.Latin1 : charset).GetBytes(value);
        var length = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            var decoded = bytes[i];
            if (isQuoted && decoded == '=' && i + 2 < bytes.Length
                && byte.TryParse(bytes.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var escaped))
            {
                decoded = escaped;
                i += 2;
            }
            bytes[length++] = decoded;
        }
        return charset.GetString(bytes, 0, length);
    }

    /// <summary>Null for one .NET does not know.</summary>
    private static Encoding? Charset(ReadOnlySpan<char> parameters)
    {
        const string key = "CHARSET=";
        foreach (var range in parameters.Split(';'))
        {
            var parameter = parameters[range];
            if (!parameter.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                return Encoding.GetEncoding(parameter[key.Length..].Trim('"').ToString());
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
        return Encoding.UTF8;
    }

    /// <summary>The value split at its semicolons, with the escaped characters put back.</summary>
    private static List<string> Fields(string value)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            var next = i + 1 < value.Length ? value[i + 1] : '\0';
            if (value[i] == ';')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else if (value[i] == '\\' && next is '\\' or ';' or ',' or ':' or 'n' or 'N')
            {
                field.Append(next is 'n' or 'N' ? '\n' : next);
                i++;
            }
            else
            {
                field.Append(value[i]);
            }
        }
        fields.Add(field.ToString());
        return fields;
    }

    private static string? ReadNumber(string value)
    {
        const string scheme = "tel:";
        value = value.Trim();
        if (value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            value = value[scheme.Length..];
        var extension = ExtensionRegex().Match(value);
        return CleanNumber(extension.Success ? value[..extension.Index] : value);
    }

    // What is dialled once connected: "," and ";" are pauses, which Android exports as "p" and "w". A digit must follow
    // a letter, or 1-800-000-PLANT would be cut to another number.
    [GeneratedRegex(@"[,;]|(?:ext|[pwx])[. ]*\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExtensionRegex();

    /// <summary>
    /// The number with its separators, in ASCII digits; null when it is not a phone number. Codes with * and # are refused:
    /// one from a stranger could change the phone's call forwarding.
    /// </summary>
    private static string? CleanNumber(string text)
    {
        if (text.Length > MaxWrittenNumberLength)
            return null;

        text = SearchTextHelper.ToAsciiDigits(text);
        // The zero in "+98 (0)21" is only for calls inside the country.
        if (text.Contains('+'))
            text = text.Replace("(0)", "");

        var number = new StringBuilder();
        var digits = 0;
        foreach (var c in text)
        {
            var category = char.GetUnicodeCategory(c);
            // Phones wrap copied numbers in direction marks, and "(+98)" would lose its plus in ToSendAddress.
            if (c is '(' or ')' || category == UnicodeCategory.Format || (number.Length == 0 && char.IsWhiteSpace(c)))
                continue;

            // iPhones write a hyphen that does not break the line.
            var written = category == UnicodeCategory.DashPunctuation ? '-' : c == '/' || char.IsWhiteSpace(c) ? ' ' : c;
            if (char.IsAsciiDigit(c))
                digits++;
            else if (number.Length == 0 ? c != '+' : written is not ('-' or '.' or ' '))
                return null;
            number.Append(written);
        }
        return digits is >= MinDigits and <= MaxDigits ? number.ToString().TrimEnd() : null;
    }

    /// <summary>One line without the characters that turn the reading direction, at most <see cref="MaxNameLength"/> long.</summary>
    private static string CleanText(string text)
    {
        var clean = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069))
                continue;

            var isBreak = Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029;
            if (Rune.IsWhiteSpace(rune) || isBreak)
            {
                if (clean.Length == 0 || (isBreak && clean[^1] == ' '))
                    continue;
            }
            if (clean.Length + rune.Utf16SequenceLength > MaxNameLength)
                break;
            clean.Append(isBreak ? " " : rune.ToString());
        }
        return clean.ToString().TrimEnd();
    }

    private static void AppendFolded(StringBuilder card, string line)
    {
        var octets = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (octets + rune.Utf8SequenceLength > FoldOctets)
            {
                card.Append("\r\n ");
                octets = 1;
            }
            card.Append(rune.ToString());
            octets += rune.Utf8SequenceLength;
        }
        card.Append("\r\n");
    }
}
