using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class ChatWallpaperTests
{
    [Theory]
    [InlineData("", WallpaperKind.Default, "")]
    [InlineData(null, WallpaperKind.Default, "")]
    [InlineData("none", WallpaperKind.None, "")]
    [InlineData("preset/sky", WallpaperKind.Preset, "sky")]
    [InlineData("file/12.jpg", WallpaperKind.File, "12.jpg")]
    [InlineData("garbage", WallpaperKind.Default, "")]
    [InlineData("preset/", WallpaperKind.Default, "")]
    public void Parses(string? value, WallpaperKind kind, string id)
    {
        Assert.Equal(new ChatWallpaper(kind, id), ChatWallpaper.Parse(value));
    }

    [Fact]
    public void RoundTrips()
    {
        foreach (var w in new[] { ChatWallpaper.None, ChatWallpaper.Default, ChatWallpaper.Preset("mint"), ChatWallpaper.File("7.jpg") })
            Assert.Equal(w, ChatWallpaper.Parse(w.Format()));
    }

    [Fact]
    public void ChatOverridesGlobal()
    {
        Assert.Equal(ChatWallpaper.Preset("rose"), ChatWallpaper.Effective("preset/rose", "preset/sky"));
        Assert.Equal(ChatWallpaper.None, ChatWallpaper.Effective("none", "preset/sky"));
        Assert.Equal(ChatWallpaper.Preset("sky"), ChatWallpaper.Effective("", "preset/sky"));
        Assert.Equal(ChatWallpaper.None, ChatWallpaper.Effective("", ""));
    }
}
