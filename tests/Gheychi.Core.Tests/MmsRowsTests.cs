using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class MmsRowsTests
{
    [Theory]
    [InlineData(1000, 1000, 220)]
    [InlineData(1200, 1000, 183.3)]
    [InlineData(4000, 1000, 165)]
    [InlineData(1, 5000, 293.3)]
    public void Tiles_OnePhoto_KeepsItsProportionsWithinLimits(int width, int height, double expected)
    {
        var tile = Assert.Single(MmsRows.Tiles(1, width, height, 220));

        Assert.Equal(220, tile.Width);
        Assert.Equal(expected, tile.Height, 1);
    }

    [Fact]
    public void Tiles_Several_FillTwoColumns()
    {
        Assert.Equal([new(0, 0, 108, 108), new(112, 0, 108, 108)], MmsRows.Tiles(2, 1, 9, 220));
        Assert.Equal([new(0, 0, 108, 108), new(112, 0, 108, 108), new(0, 112, 220, 108)], MmsRows.Tiles(3, 1, 9, 220));
        Assert.Equal(MmsRows.Tiles(4, 1, 1, 220), MmsRows.Tiles(30, 1, 1, 220));
        Assert.Equal(new(112, 112, 108, 108), MmsRows.Tiles(4, 1, 1, 220)[3]);
    }

    [Fact]
    public void Tiles_NoRoom_AreNotNegative() =>
        Assert.All(MmsRows.Tiles(4, 1, 1, 0), t => Assert.True(t is { Width: >= 0, Height: >= 0 }));

    [Theory]
    [InlineData(4000, 3000, 220, 165, 660)]
    [InlineData(4000, 1000, 220, 165, 1980)]
    [InlineData(1000, 4000, 108, 108, 1296)]
    [InlineData(60000, 10, 108, 108, 2048)]
    public void PixelsFor_CoversTheTile(int width, int height, double tileWidth, double tileHeight, int expected) =>
        Assert.Equal(expected, MmsRows.PixelsFor(width, height, new(0, 0, tileWidth, tileHeight), 3));

    [Theory]
    [InlineData(4000, 660, 4)]
    [InlineData(1320, 660, 2)]
    [InlineData(1319, 660, 1)]
    [InlineData(300, 660, 1)]
    [InlineData(4096, 4096, 1)]
    [InlineData(8000, 4096, 2)]
    public void SampleSize_GivesWhatIsAskedWithinTheLimit(int longest, int pixels, int expected) =>
        Assert.Equal(expected, MmsRows.SampleSize(longest, pixels));

    [Fact]
    public void Shown_CutsOnlyWhatIsTooLong()
    {
        var fits = new string('a', MmsRows.MaxShownChars);

        Assert.Same(fits, MmsRows.Shown(fits));
        Assert.Equal(fits + "…", MmsRows.Shown(fits + "b"));
        // Never half of an emoji.
        Assert.False(char.IsHighSurrogate(MmsRows.Shown(fits[1..] + "\U0001F600")[^2]));
    }

    [Theory]
    [InlineData("invoice\u202Egpj.apk", "invoicegpj.apk")]
    [InlineData("نامه\u200Cها.pdf", "نامه\u200Cها.pdf")]
    [InlineData("a\r\nb", "ab")]
    [InlineData(" \u200B ", "")]
    [InlineData(null, "")]
    public void FileName_ShowsWhatIsThere(string? name, string expected) => Assert.Equal(expected, MmsRows.FileName(name));

    [Theory]
    [InlineData(1, "1", false)]
    [InlineData(84 * 1024, "84", false)]
    [InlineData(1048575, "1", true)]
    [InlineData(1468006, "1.4", true)]
    [InlineData(3 * 1048576, "3", true)]
    public void Size_IsShort(long bytes, string number, bool isMegabytes) =>
        Assert.Equal((number, isMegabytes), MmsRows.Size(bytes));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    public void Expiry_AbsurdDate_IsNone(long ms) => Assert.Null(MmsRows.Expiry(ms));

    [Fact]
    public void Expiry_RealDate_IsLocal()
    {
        var at = new DateTimeOffset(2026, 12, 27, 9, 30, 0, TimeSpan.Zero);

        Assert.Equal(at.LocalDateTime, MmsRows.Expiry(at.ToUnixTimeMilliseconds()));
    }

    [Theory]
    [InlineData("Mina Karimi", "M\u200CK")]
    [InlineData("mina", "M")]
    [InlineData("Mina de la Karimi (work)", "M\u200CK")]
    [InlineData("مینا کریمی", "م\u200Cک")]
    [InlineData("09120000000", "")]
    [InlineData("", "")]
    public void Initials_AreOfTheFirstAndLastName(string name, string expected) =>
        Assert.Equal(expected, MmsRows.Initials(name));
}
