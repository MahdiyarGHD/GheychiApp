using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.Services;
using Gheychi.App.Theming;
using Gheychi.Core.Services;

namespace Gheychi.App.Ui;

/// <summary>The wallpaper choice sheet shared by the chat profile (a thread) and Appearance settings (thread 0).</summary>
public static class WallpaperPicker
{
    public static string Describe(ChatWallpaper wallpaper, bool global)
    {
        var loc = LocalizationManager.Instance;
        return wallpaper.Kind switch
        {
            WallpaperKind.Preset => WallpaperPresets.All.FirstOrDefault(p => p.Id == wallpaper.Id).NameKey is { } key ? loc[key] : loc["Wallpaper_None"],
            WallpaperKind.File => loc["Wallpaper_Photo"],
            WallpaperKind.None => loc["Wallpaper_None"],
            _ => global ? loc["Wallpaper_None"] : loc["Wallpaper_Default"]
        };
    }

    public static async Task ChooseAsync(long threadId)
    {
        var loc = LocalizationManager.Instance;
        var options = new List<(string Label, ChatWallpaper? Value)>();
        if (threadId != 0)
            options.Add((loc["Wallpaper_Default"], ChatWallpaper.Default));
        options.Add((loc["Wallpaper_None"], ChatWallpaper.None));
        options.AddRange(WallpaperPresets.All.Select(p => (loc[p.NameKey], (ChatWallpaper?)ChatWallpaper.Preset(p.Id))));
        options.Add((loc["Wallpaper_ChoosePhoto"], null));

        var picked = await Dialogs.ActionSheetAsync(loc["Wallpaper_Title"], loc["Chat_Cancel"], null, [.. options.Select(o => o.Label)]);
        var index = options.FindIndex(o => o.Label == picked);
        if (index < 0)
            return;

        if (options[index].Value is { } value)
        {
            ChatWallpapers.Set(threadId, value);
            return;
        }

        var name = ChatWallpapers.FileName(threadId);
        if (await WallpaperFiles.PickAsync() is { } uri && await WallpaperFiles.SaveAsync(uri, name))
            MainThread.BeginInvokeOnMainThread(() => ChatWallpapers.Set(threadId, ChatWallpaper.File(name)));
    }
}
