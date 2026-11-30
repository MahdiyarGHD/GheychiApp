using System.IO.Compression;
using System.Text;
using Gheychi.Core.Spam;

namespace Gheychi.Infrastructure.Spam;

/// <summary>A loaded linear model (spam.lin, written by the sms-spam-dataset trainer), ready to score texts.</summary>
public sealed class SpamModel
{
    private const int Magic = 0x314D4C47; // "GLM1"

    // Per thread, so scoring needs no lock; cleared on every call.
    [ThreadStatic]
    private static Dictionary<int, int>? t_counts;

    private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _terms;
    private readonly float[] _idf;
    private readonly float[] _weight;
    private readonly bool[] _isWord;
    private readonly float _bias;
    private readonly bool _normalize;

    private SpamModel(int version, Dictionary<string, int> terms, float[] idf, float[] weight, bool[] isWord, float bias, bool normalize)
    {
        Version = version;
        _terms = terms.GetAlternateLookup<ReadOnlySpan<char>>();
        _idf = idf;
        _weight = weight;
        _isWord = isWord;
        _bias = bias;
        _normalize = normalize;
    }

    public int Version { get; }

    /// <summary>Loads the model a manifest folder describes.</summary>
    /// <exception cref="InvalidDataException">The folder does not hold a usable model.</exception>
    public static SpamModel Load(string directory)
    {
        try
        {
            var manifest = SpamModelManifest.Read(Path.Combine(directory, SpamModelManifest.FileName));
            using var file = File.OpenRead(Path.Combine(directory, manifest.ModelFile));
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new BinaryReader(gzip, Encoding.UTF8);
            if (reader.ReadInt32() != Magic)
                throw new InvalidDataException("Not a linear spam model.");
            var features = reader.ReadInt32();
            if (features != SpamFeatures.Version)
                throw new InvalidDataException($"The spam model needs features {features}; this app has {SpamFeatures.Version}.");

            var bias = reader.ReadSingle();
            var count = reader.ReadInt32();
            if (count <= 0)
                throw new InvalidDataException("The spam model has no terms.");
            var terms = new Dictionary<string, int>(count, StringComparer.Ordinal);
            var idf = new float[count];
            var weight = new float[count];
            var isWord = new bool[count];
            for (var i = 0; i < count; i++)
            {
                var key = reader.ReadString();
                // Char n-grams that split an emoji hold a lone surrogate, which the trainer's UTF-8 writer turns into
                // U+FFFD, so v10 has a few such keys more than once. Scoring never builds U+FFFD keys; they never match.
                terms.TryAdd(key, i);
                idf[i] = reader.ReadSingle();
                weight[i] = reader.ReadSingle();
                isWord[i] = key.StartsWith("w:", StringComparison.Ordinal);
            }

            return new SpamModel(manifest.Version, terms, idf, weight, isWord, bias, manifest.Normalizer > 0);
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            // Includes a folder an older app version installed, which holds manifest.json and spam.mlnet only.
            throw new InvalidDataException("The spam model could not be loaded.", ex);
        }
    }

    // The trainer's features: TF-IDF, with the word and the char n-grams each L2-normalized on their own. Two classes, so
    // the spam probability is the sigmoid of the spam-minus-ham score.
    public float Score(string text)
    {
        var counts = t_counts ??= new Dictionary<int, int>();
        counts.Clear();
        var sink = new Sink(_terms, counts);
        SpamFeatures.Visit(_normalize ? TextNormalizer.Normalize(text) : text, ref sink);

        double wordDot = 0, wordSquares = 0, charDot = 0, charSquares = 0;
        foreach (var (term, count) in counts)
        {
            var value = count * (double)_idf[term];
            if (_isWord[term])
            {
                wordDot += value * _weight[term];
                wordSquares += value * value;
            }
            else
            {
                charDot += value * _weight[term];
                charSquares += value * value;
            }
        }

        var z = _bias
            + (wordSquares > 0 ? wordDot / Math.Sqrt(wordSquares) : 0)
            + (charSquares > 0 ? charDot / Math.Sqrt(charSquares) : 0);
        return (float)(1 / (1 + Math.Exp(-z)));
    }

    private readonly struct Sink(Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> terms, Dictionary<int, int> counts)
        : SpamFeatures.ISink
    {
        public void Add(ReadOnlySpan<char> key)
        {
            if (terms.TryGetValue(key, out var term))
                counts[term] = counts.TryGetValue(term, out var count) ? count + 1 : 1;
        }
    }
}
