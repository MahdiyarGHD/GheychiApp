using System.Globalization;

namespace Gheychi.Core.Mms;

/// <summary>A photo's place in its message, in dips from the top left corner of all of them.</summary>
public readonly record struct MmsTile(double X, double Y, double Width, double Height);

/// <summary>A photo with its size as it is seen, turned the way its camera noted.</summary>
public sealed record SizedPhoto(MmsAttachment File, int Width, int Height);

/// <summary>
/// How a multimedia message looks in the chat, as far as that is known before a photo is decoded: a row must not change
/// its height once it is in the list.
/// </summary>
public static class MmsRows
{
    public const double PhotoWidth = 220;
    public const int MaxTiles = 4;

    /// <summary>A phone is busy for a tenth of a second laying out this much text; a message can hold twenty times more.</summary>
    public const int MaxShownChars = 5000;

    /// <summary>The longest side of a picture in memory: many phones draw nothing longer.</summary>
    public const int MaxPixels = 4096;

    private const double Gap = 4;
    private const double Tallest = 3.0 / 4, Widest = 4.0 / 3;

    /// <summary>
    /// One photo in its own proportions, between 3:4 and 4:3; several as squares in two columns, an odd last one across both.
    /// </summary>
    /// <param name="photoWidth">Of the first photo, like <paramref name="photoHeight"/>, in pixels, as it is seen.</param>
    /// <param name="width">What the message has room for.</param>
    public static MmsTile[] Tiles(int count, int photoWidth, int photoHeight, double width)
    {
        if (count == 1)
            return [new(0, 0, width, width / Math.Clamp((double)photoWidth / photoHeight, Tallest, Widest))];

        var side = Math.Max(0, (width - Gap) / 2);
        var tiles = new MmsTile[Math.Min(count, MaxTiles)];
        for (var i = 0; i < tiles.Length; i++)
        {
            var isAcross = i == tiles.Length - 1 && i % 2 == 0;
            tiles[i] = new(i % 2 * (side + Gap), i / 2 * (side + Gap), isAcross ? width : side, side);
        }

        return tiles;
    }

    /// <summary>How long a photo's longer side has to be, in pixels, to fill a tile that cuts off what does not fit.</summary>
    public static int PixelsFor(int photoWidth, int photoHeight, MmsTile tile, double scaling)
    {
        var fill = Math.Max(tile.Width / photoWidth, tile.Height / photoHeight);
        return (int)Math.Clamp(Math.Ceiling(Math.Max(photoWidth, photoHeight) * fill * scaling), 1, 2048);
    }

    /// <summary>
    /// By how much a decoder is to divide the sides, in powers of two: the most that still gives <paramref name="pixels"/>, and
    /// more only where the picture would be longer than <see cref="MaxPixels"/> (50 megapixels take 200 MB).
    /// </summary>
    public static int SampleSize(int longestSide, int pixels)
    {
        var sample = 1;
        while (longestSide / (sample * 2) >= pixels || longestSide / sample > MaxPixels)
            sample *= 2;
        return sample;
    }

    /// <summary>The start of a text too long to lay out; any other text as it is.</summary>
    public static string Shown(string text) => MmsConversation.Cut(text, MaxShownChars);

    /// <summary>A file's name as it is shown. Empty when nothing is left of it.</summary>
    public static string FileName(string? name) =>
        MmsConversation.Cut(string.Concat((name ?? string.Empty).Where(SharedFile.IsShown)).Trim(), 100);

    /// <summary>Whole kilobytes, or megabytes with one decimal from the first one on.</summary>
    public static (string Number, bool IsMegabytes) Size(long bytes)
    {
        var kilobytes = Math.Max(1, (bytes + 512) / 1024);
        return kilobytes < 1024
            ? (kilobytes.ToString(CultureInfo.InvariantCulture), false)
            : ((bytes / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture), true);
    }

    /// <summary>When a message expires, in local time; null when it is unknown or no real date. Another app wrote it, from what a stranger sent.</summary>
    public static DateTime? Expiry(long ms) =>
        ms > 0 && ms < 4102444800000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime : null;

    /// <summary>The first letters of the first and the last word; empty for a name without letters.</summary>
    public static string Initials(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetter(w, 0)).ToArray();
        if (words.Length == 0)
            return string.Empty;

        var first = Letter(words[0]);
        // The joiner between keeps Persian letters from being written as one word.
        return words.Length == 1 ? first : $"{first}\u200C{Letter(words[^1])}";

        static string Letter(string word) => StringInfo.GetNextTextElement(word).ToUpperInvariant();
    }
}
