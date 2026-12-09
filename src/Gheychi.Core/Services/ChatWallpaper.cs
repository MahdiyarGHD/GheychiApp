namespace Gheychi.Core.Services;

public enum WallpaperKind
{
    /// <summary>A chat that follows the global wallpaper.</summary>
    Default,
    None,
    Preset,
    File
}

/// <summary>
/// A chat background as stored in preferences: "" (default), "none", "preset/&lt;id&gt;" or "file/&lt;name&gt;". No ':' or
/// ',' because the per-thread map is stored as "id:value,...".
/// </summary>
public readonly record struct ChatWallpaper(WallpaperKind Kind, string Id)
{
    public static readonly ChatWallpaper Default = new(WallpaperKind.Default, string.Empty);
    public static readonly ChatWallpaper None = new(WallpaperKind.None, string.Empty);

    public static ChatWallpaper Preset(string id) => new(WallpaperKind.Preset, id);

    public static ChatWallpaper File(string name) => new(WallpaperKind.File, name);

    public static ChatWallpaper Parse(string? value)
    {
        if (value == "none")
            return None;
        if (value?.Split('/', 2) is [var kind, { Length: > 0 } id])
        {
            if (kind == "preset")
                return Preset(id);
            if (kind == "file")
                return File(id);
        }

        return Default;
    }

    public string Format() => Kind switch
    {
        WallpaperKind.None => "none",
        WallpaperKind.Preset => "preset/" + Id,
        WallpaperKind.File => "file/" + Id,
        _ => string.Empty
    };

    /// <summary>What a chat shows: its own choice, else the global one, else nothing.</summary>
    public static ChatWallpaper Effective(string? perChat, string? global)
    {
        var chat = Parse(perChat);
        if (chat.Kind != WallpaperKind.Default)
            return chat;
        var all = Parse(global);
        return all.Kind == WallpaperKind.Default ? None : all;
    }
}
