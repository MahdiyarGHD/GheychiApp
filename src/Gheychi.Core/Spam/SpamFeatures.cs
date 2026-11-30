using System.Buffers;

namespace Gheychi.Core.Spam;

/// <summary>
/// The n-grams the linear spam model scores. The sms-spam-dataset trainer builds the same keys (Normalizer/SpamFeatures.cs,
/// which only has <see cref="Count"/>); both are tested against the same feature vectors. Change both together and bump
/// <see cref="Version"/>.
/// </summary>
public static class SpamFeatures
{
    public const int Version = 1;
    private const int MaxCharGram = 4;
    private const int StackLimit = 256;

    public interface ISink
    {
        void Add(ReadOnlySpan<char> key);
    }

    // Expects TextNormalizer output. Keys are "w:" + 1 to 3 words joined by one space, and "c:" + 1 to 4 chars of the
    // text between start/end markers, so char n-grams also see spacing and the first/last letters.
    // Each key is handed over once per occurrence, in a buffer reused for the next one.
    public static void Visit<TSink>(string text, ref TSink sink) where TSink : struct, ISink
    {
        var lower = text.ToLowerInvariant();
        char[]? rented = null;
        // A word trigram is never longer than the text it came from.
        var buffer = lower.Length + 2 <= StackLimit
            ? stackalloc char[StackLimit]
            : rented = ArrayPool<char>.Shared.Rent(lower.Length + 2);
        try
        {
            buffer[0] = 'w';
            buffer[1] = ':';
            (int Start, int End) previous = default, beforePrevious = default;
            var seen = 0;
            for (var i = 0; i < lower.Length;)
            {
                while (i < lower.Length && char.IsWhiteSpace(lower[i]))
                    i++;
                if (i == lower.Length)
                    break;
                var start = i;
                while (i < lower.Length && !char.IsWhiteSpace(lower[i]))
                    i++;

                var word = (start, i);
                sink.Add(WordKey(buffer, lower, word, default, default, 1));
                if (seen >= 1)
                    sink.Add(WordKey(buffer, lower, previous, word, default, 2));
                if (seen >= 2)
                    sink.Add(WordKey(buffer, lower, beforePrevious, previous, word, 3));
                beforePrevious = previous;
                previous = word;
                seen++;
            }

            Span<char> key = stackalloc char[MaxCharGram + 2];
            key[0] = 'c';
            key[1] = ':';
            var marked = lower.Length + 2;
            for (var i = 0; i < marked; i++)
            {
                for (var n = 1; n <= MaxCharGram && i + n <= marked; n++)
                {
                    var at = i + n - 1;
                    key[n + 1] = at == 0 ? '\u0002' : at == marked - 1 ? '\u0003' : lower[at - 1];
                    sink.Add(key[..(n + 2)]);
                }
            }
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    public static Dictionary<string, int> Count(string text)
    {
        var sink = new CountingSink(new Dictionary<string, int>(StringComparer.Ordinal));
        Visit(text, ref sink);
        return sink.Counts;
    }

    private static ReadOnlySpan<char> WordKey(
        Span<char> buffer, string text, (int Start, int End) first, (int Start, int End) second, (int Start, int End) third, int words)
    {
        var length = 2;
        Append(buffer, ref length, text, first);
        if (words >= 2)
        {
            buffer[length++] = ' ';
            Append(buffer, ref length, text, second);
        }
        if (words == 3)
        {
            buffer[length++] = ' ';
            Append(buffer, ref length, text, third);
        }
        return buffer[..length];
    }

    private static void Append(Span<char> buffer, ref int length, string text, (int Start, int End) word)
    {
        text.AsSpan(word.Start, word.End - word.Start).CopyTo(buffer[length..]);
        length += word.End - word.Start;
    }

    private readonly struct CountingSink(Dictionary<string, int> counts) : ISink
    {
        public Dictionary<string, int> Counts { get; } = counts;

        public void Add(ReadOnlySpan<char> key)
        {
            var name = key.ToString();
            Counts[name] = Counts.TryGetValue(name, out var count) ? count + 1 : 1;
        }
    }
}
