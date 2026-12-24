using System.Text;

namespace Gheychi.Core.Mms;

/// <summary>Writes the value forms of WSP that <see cref="MmsPduReader"/> reads.</summary>
internal sealed class MmsPduWriter(int capacity = 0)
{
    private readonly MemoryStream _stream = new(capacity);

    public int Length => (int)_stream.Length;

    public byte[] ToArray() => _stream.ToArray();

    public void Octets(params ReadOnlySpan<byte> octets) => _stream.Write(octets);

    public void Append(MmsPduWriter other) => other._stream.WriteTo(_stream);

    public void UintVar(int value)
    {
        for (var shift = 28; shift > 0; shift -= 7)
        {
            if (value >> shift != 0)
                Octets((byte)((value >> shift) | 0x80));
        }

        Octets((byte)(value & 0x7F));
    }

    /// <summary>A value with its length before it.</summary>
    public void Block(MmsPduWriter value)
    {
        if (value.Length <= 30)
        {
            Octets((byte)value.Length);
        }
        else
        {
            Octets(31);
            UintVar(value.Length);
        }

        Append(value);
    }

    public void Text(ReadOnlySpan<byte> text)
    {
        if (text is [>= 0x80, ..])
            Octets(0x7F);
        Octets(text);
        Octets(0);
    }

    // A zero would end the text early, and a text that begins with a control character reads as a length.
    public void Text(string text) =>
        Text(Encoding.UTF8.GetBytes(string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c))));

    /// <summary>A text that names its charset, UTF-8.</summary>
    public void EncodedText(string text)
    {
        var value = new MmsPduWriter();
        value.Octets(MmsPdu.Utf8);
        value.Text(text);
        Block(value);
    }

    public void MediaType(string contentType)
    {
        var number = MmsWellKnown.NumberOf(contentType);
        if (number >= 0)
            Octets((byte)(number | 0x80));
        else
            Text(contentType);
    }
}
