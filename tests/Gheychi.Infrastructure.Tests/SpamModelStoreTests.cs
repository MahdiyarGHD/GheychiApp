using System.Text;
using System.Text.Json.Nodes;
using Gheychi.Core.Spam;
using Gheychi.Infrastructure.Spam;
using Xunit;

namespace Gheychi.Infrastructure.Tests;

// The bundled model is the latest release of the dataset repository, fetched by the build, so its version is read
// rather than assumed.
public sealed class SpamModelStoreTests : IDisposable
{
    private static readonly string BundledDirectory = Path.Combine(AppContext.BaseDirectory, "SpamModel");
    private static readonly SpamModelManifest Bundled = SpamModelManifest.Read(Path.Combine(BundledDirectory, SpamModelManifest.FileName));

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gheychi_spam_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private SpamModelStore CreateStore() =>
        new(_root, name => Task.FromResult<Stream>(File.OpenRead(Path.Combine(BundledDirectory, name))));

    private static Stream Manifest(int version, Action<JsonObject>? change = null)
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(BundledDirectory, SpamModelManifest.FileName)))!.AsObject();
        json["version"] = version;
        json["model"] = "next.lin";
        change?.Invoke(json);
        return new MemoryStream(Encoding.UTF8.GetBytes(json.ToJsonString()));
    }

    private static Stream BundledModel() => File.OpenRead(Path.Combine(BundledDirectory, Bundled.ModelFile));

    private static string VersionName(int version) => version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task BundledModel_IsInstalledAndScoresSpamAboveDefaultThreshold()
    {
        var classifier = new LinearSpamClassifier(CreateStore());

        var spam = await classifier.ScoreAsync("تخفیف ویژه ۷۰ درصد فقط امروز! برای خرید روی لینک کلیک کنید lnkd.ir/abc لغو۱۱");
        var personal = await classifier.ScoreAsync("سلام عزیزم، شب میای خونه؟");

        Assert.NotNull(spam);
        Assert.NotNull(personal);
        Assert.Equal(Bundled.Version, spam.Value.ModelVersion);
        Assert.True(spam.Value.Probability >= SpamDetector.DefaultThreshold);
        Assert.True(personal.Value.Probability < SpamDetector.DefaultThreshold);
        Assert.True(Directory.Exists(Path.Combine(_root, VersionName(Bundled.Version))));
    }

    // Pins the export: signs, term order and IDF. The texts are already normalized, and normalizing again changes nothing.
    [Fact]
    public void BundledModel_MatchesTheTrainersScores()
    {
        var model = SpamModel.Load(BundledDirectory);
        var checks = JsonNode.Parse(File.ReadAllText(Path.Combine(BundledDirectory, SpamModelManifest.FileName)))!["check"]!.AsArray();

        Assert.NotEmpty(checks);
        foreach (var check in checks)
            Assert.Equal(check!["score"]!.GetValue<float>(), model.Score(check["text"]!.GetValue<string>()), 0.0001f);
    }

    // An older app version downloaded the same version number in its ML.NET format (manifest.json + spam.mlnet).
    [Fact]
    public async Task OldFormatFolder_OfTheBundledVersion_IsReplaced()
    {
        var old = Path.Combine(_root, VersionName(Bundled.Version));
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "manifest.json"), """{"version":1,"model":"spam.mlnet"}""");
        File.WriteAllBytes(Path.Combine(old, "spam.mlnet"), [1, 2, 3]);

        var classifier = new LinearSpamClassifier(CreateStore());

        Assert.Equal(Bundled.Version, (await classifier.ScoreAsync("hello"))?.ModelVersion);
        Assert.True(File.Exists(Path.Combine(old, SpamModelManifest.FileName)));
        Assert.False(File.Exists(Path.Combine(old, "spam.mlnet")));
    }

    [Fact]
    public async Task OldFormatFolder_OfAnOlderVersion_IsRemoved()
    {
        var old = Path.Combine(_root, VersionName(Bundled.Version - 1));
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "manifest.json"), "{}");
        var classifier = new LinearSpamClassifier(CreateStore());
        Assert.Equal(Bundled.Version, (await classifier.ScoreAsync("hello"))?.ModelVersion);

        await using var manifest = Manifest(Bundled.Version + 1);
        await using var model = BundledModel();
        Assert.True(await classifier.InstallAsync(manifest, model));

        Assert.False(Directory.Exists(old));
    }

    [Fact]
    public async Task InstallAsync_NewerVersion_BecomesActiveAndRemovesOlder()
    {
        var classifier = new LinearSpamClassifier(CreateStore());
        Assert.Equal(Bundled.Version, await classifier.GetActiveVersionAsync());

        await using var manifest = Manifest(Bundled.Version + 1);
        await using var model = BundledModel();
        Assert.True(await classifier.InstallAsync(manifest, model));

        Assert.Equal(Bundled.Version + 1, await classifier.GetActiveVersionAsync());
        Assert.Equal(Bundled.Version + 1, (await classifier.ScoreAsync("hello"))?.ModelVersion);
        Assert.False(Directory.Exists(Path.Combine(_root, VersionName(Bundled.Version))));
    }

    [Fact]
    public async Task InstalledNewerVersion_SurvivesRestart_AndBundledIsNotReinstalled()
    {
        var first = new LinearSpamClassifier(CreateStore());
        await using (var manifest = Manifest(Bundled.Version + 2))
        await using (var model = BundledModel())
            Assert.True(await first.InstallAsync(manifest, model));

        var afterRestart = new LinearSpamClassifier(CreateStore());
        await afterRestart.WarmUpAsync();

        Assert.Equal(Bundled.Version + 2, await afterRestart.GetActiveVersionAsync());
        Assert.False(Directory.Exists(Path.Combine(_root, VersionName(Bundled.Version))));
    }

    [Fact]
    public async Task ActiveVersion_BeforeTheModelIsLoaded_IsReadWithoutInstallingIt()
    {
        var classifier = new LinearSpamClassifier(CreateStore());

        Assert.Equal(Bundled.Version, await classifier.GetActiveVersionAsync());
        Assert.False(Directory.Exists(Path.Combine(_root, VersionName(Bundled.Version))));
    }

    [Fact]
    public async Task ActiveVersion_BeforeTheModelIsLoaded_PrefersANewerInstalledOne()
    {
        await using (var manifest = Manifest(Bundled.Version + 3))
        await using (var model = BundledModel())
            Assert.True(await new LinearSpamClassifier(CreateStore()).InstallAsync(manifest, model));

        Assert.Equal(Bundled.Version + 3, await new LinearSpamClassifier(CreateStore()).GetActiveVersionAsync());
    }

    [Fact]
    public async Task InstallAsync_SameVersion_IsRejected()
    {
        var classifier = new LinearSpamClassifier(CreateStore());

        await using var manifest = Manifest(Bundled.Version);
        await using var model = BundledModel();

        Assert.False(await classifier.InstallAsync(manifest, model));
        Assert.Equal(Bundled.Version, await classifier.GetActiveVersionAsync());
    }

    [Fact]
    public async Task InstallAsync_CorruptModel_KeepsActiveModel()
    {
        var classifier = new LinearSpamClassifier(CreateStore());

        await using var manifest = Manifest(Bundled.Version + 1);
        await using var model = new MemoryStream([1, 2, 3, 4]);

        Assert.False(await classifier.InstallAsync(manifest, model));
        Assert.Equal(Bundled.Version, await classifier.GetActiveVersionAsync());
        Assert.Equal([VersionName(Bundled.Version)], Directory.GetDirectories(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task InstallAsync_NewerNormalizerThanThisApp_IsRejected()
    {
        var classifier = new LinearSpamClassifier(CreateStore());

        await using var manifest = Manifest(Bundled.Version + 1, json => json["normalizer"] = TextNormalizer.Version + 1);
        await using var model = BundledModel();

        Assert.False(await classifier.InstallAsync(manifest, model));
        Assert.Equal(Bundled.Version, await classifier.GetActiveVersionAsync());
    }

    [Fact]
    public async Task MissingBundledModel_ScoresNothing()
    {
        var store = new SpamModelStore(_root, _ => throw new FileNotFoundException());
        var classifier = new LinearSpamClassifier(store);

        Assert.Null(await classifier.ScoreAsync("hello"));
        Assert.Null(await classifier.GetActiveVersionAsync());
    }

    [Theory]
    [InlineData("../evil.mlnet")]
    [InlineData("sub/model.mlnet")]
    [InlineData("manifest-linear.json")]
    [InlineData("")]
    public void Manifest_RejectsModelNamesThatAreNotPlainFiles(string model)
    {
        var json = $$"""{"version":2,"model":"{{model}}","textColumn":"t","labelColumn":"l","spamLabel":"s"}""";

        Assert.Throws<InvalidDataException>(() => SpamModelManifest.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Manifest_ReadsReleaseFields_AndDefaultsToRawText()
    {
        var release = SpamModelManifest.Parse(Encoding.UTF8.GetBytes(
            """{"version":4,"model":"spam.mlnet","textColumn":"Text","labelColumn":"Label","spamLabel":"spam","normalizer":1,"size":123,"sha256":"ab"}"""));
        var legacy = SpamModelManifest.Parse(Encoding.UTF8.GetBytes(
            """{"version":1,"model":"spam-v1.mlnet","textColumn":"t","labelColumn":"l","spamLabel":"s"}"""));

        Assert.Equal((1, 123L, "ab"), (release.Normalizer, release.Size, release.Sha256));
        Assert.Equal((0, (long?)null, (string?)null), (legacy.Normalizer, legacy.Size, legacy.Sha256));
    }
}
