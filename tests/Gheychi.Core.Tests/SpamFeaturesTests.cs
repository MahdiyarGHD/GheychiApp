using System.Text.Json;
using Gheychi.Core.Spam;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class SpamFeaturesTests
{
    // A copy of Normalizer/feature-vectors.json in the sms-spam-dataset repository. Each expected list holds every key
    // once per occurrence.
    public static TheoryData<string, string[]> Vectors()
    {
        var data = new TheoryData<string, string[]>();
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SpamFeatureVectors.json")));
        foreach (var vector in document.RootElement.EnumerateArray())
            data.Add(vector.GetProperty("input").GetString()!,
                vector.GetProperty("expected").EnumerateArray().Select(e => e.GetString()!).ToArray());
        return data;
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Count_MatchesTrainingVector(string input, string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal), Flatten(SpamFeatures.Count(input)));

    // The trainer builds keys with string operations; the app builds them in spans. Covers whitespace runs, tabs and
    // newlines, mixed case, and a text long enough for the rented buffer.
    [Theory]
    [InlineData("سلام  خوبی؟\tامشب\nمیای")]
    [InlineData("  leading and trailing  ")]
    [InlineData("ONE")]
    [InlineData("a b c d e")]
    [InlineData("\n\n")]
    public void Count_MatchesTheTrainersStringVersion(string input) =>
        Assert.Equal(Flatten(TrainerCount(input)), Flatten(SpamFeatures.Count(input)));

    [Fact]
    public void Count_MatchesTheTrainersStringVersion_ForLongText()
    {
        var input = string.Concat(Enumerable.Repeat("تخفیف ویژه [RANDOM_NUMBER] درصد  فقط امروز ", 20));
        Assert.True(input.Length > 256);
        Assert.Equal(Flatten(TrainerCount(input)), Flatten(SpamFeatures.Count(input)));
    }

    private static IEnumerable<string> Flatten(Dictionary<string, int> counts) =>
        counts.SelectMany(pair => Enumerable.Repeat(pair.Key, pair.Value)).Order(StringComparer.Ordinal).ToArray();

    // Normalizer/SpamFeatures.Count in the sms-spam-dataset repository, verbatim.
    private static Dictionary<string, int> TrainerCount(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lower = text.ToLowerInvariant();

        var words = lower.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var n = 1; n <= 3; n++)
            for (var i = 0; i + n <= words.Length; i++)
                Add("w:" + string.Join(' ', words, i, n));

        var marked = "\u0002" + lower + "\u0003";
        for (var n = 1; n <= 4; n++)
            for (var i = 0; i + n <= marked.Length; i++)
                Add("c:" + marked.Substring(i, n));

        return counts;

        void Add(string key) => counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
    }
}
