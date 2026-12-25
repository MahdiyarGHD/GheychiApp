using System.Text;

namespace Gheychi.Core.Mms;

/// <summary>
/// Reads the value forms of WSP (WAP-230, 8.4.2). Whatever does not fit in the octets left is an
/// <see cref="InvalidDataException"/>, before anything is allocated for it.
/// </summary>
internal ref struct MmsPduReader(ReadOnlySpan<byte> octets)
{
    private const byte Quote = 0x7F;

    private readonly ReadOnlySpan<byte> _octets = octets;

    public int Position { get; private set; }

    public readonly bool AtEnd => Position == _octets.Length;

    public readonly byte Peek() => AtEnd ? throw Malformed() : _octets[Position];

    public byte Octet()
    {
        var octet = Peek();
        Position++;
        return octet;
    }

    public ReadOnlySpan<byte> Take(int count)
    {
        if (count > _octets.Length - Position)
            throw Malformed();

        var taken = _octets.Slice(Position, count);
        Position += count;
        return taken;
    }

    public int UintVar()
    {
        long value = 0;
        for (var i = 0; i < 5; i++)
        {
            var octet = Octet();
            value = (value << 7) | (uint)(octet & 0x7F);
            if (octet < 0x80)
                return value <= int.MaxValue ? (int)value : throw Malformed();
        }

        throw Malformed();
    }

    /// <summary>What a value-length covers.</summary>
    public MmsPduReader Block()
    {
        var first = Octet();
        return new MmsPduReader(Take(first switch
        {
            < 31 => first,
            31 => UintVar(),
            _ => throw Malformed()
        }));
    }

    /// <summary>A short or a long integer.</summary>
    public long Integer()
    {
        var first = Octet();
        if (first >= 0x80)
            return first & 0x7F;
        if (first > sizeof(long))
            throw Malformed();

        long value = 0;
        foreach (var octet in Take(first))
            value = (value << 8) | octet;
        return value >= 0 ? value : throw Malformed();
    }

    public ReadOnlySpan<byte> Text()
    {
        var length = _octets[Position..].IndexOf((byte)0);
        return length < 0 ? throw Malformed() : Unquoted(Take(length + 1)[..length]);
    }

    /// <summary>One character for each octet, for what goes back as it came.</summary>
    public string Latin1() => Encoding.Latin1.GetString(Text());

    /// <summary>A text with or without a charset of its own.</summary>
    public string EncodedText()
    {
        if (Peek() >= 0x20)
            return MmsWellKnown.Decode(Text(), null);

        var block = Block();
        if (block.AtEnd)
            return string.Empty;

        var charset = block.Peek() is >= 0x20 and < 0x80 ? null : MmsWellKnown.Charset(block.Integer());
        // The length can cover more than the text, which ends at its zero.
        return MmsWellKnown.Decode(Unquoted(block._octets[block.Position..]), charset).Split('\0', 2)[0];
    }

    /// <summary>Without parameters, in lower case.</summary>
    public string MediaType()
    {
        if (Peek() is < 0x20 or >= 0x80)
            return MmsWellKnown.ContentType(Integer());

        var type = Latin1().Split(';')[0].Trim().ToLowerInvariant();
        return type.Length > 0 ? type : MmsWellKnown.AnyBytes;
    }

    /// <summary>Its first octet tells how long any value is, whatever it means.</summary>
    public void SkipValue()
    {
        switch (Peek())
        {
            case >= 0x80:
                Octet();
                break;
            case >= 0x20:
                Text();
                break;
            default:
                Block();
                break;
        }
    }

    // A text that begins with an octet above 127 has a quote before it, so that it does not pass for a number.
    private static ReadOnlySpan<byte> Unquoted(ReadOnlySpan<byte> text) => text is [Quote, >= 0x80, ..] ? text[1..] : text;

    private static InvalidDataException Malformed() => new("Malformed MMS PDU.");
}
