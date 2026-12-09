using Gheychi.App.Platforms.Android.Services;
using Gheychi.Core.Notifications;
using Gheychi.Core.Services;

namespace Gheychi.App.Services;

/// <summary>Reads and changes chat wallpapers; thread id 0 is the default for every chat.</summary>
public static class ChatWallpapers
{
    /// <summary>A wallpaper changed: the thread id, or 0 for the default.</summary>
    public static event Action<long>? Changed;

    private static IThreadSettings? Settings => IPlatformApplication.Current?.Services.GetService<IThreadSettings>();

    public static string FileName(long threadId) => threadId == 0 ? "default.jpg" : $"{threadId}.jpg";

    public static ChatWallpaper Stored(long threadId) =>
        ChatWallpaper.Parse(threadId == 0 ? AppPreferences.ChatWallpaper : Settings?.GetWallpaper(threadId));

    public static ChatWallpaper For(long threadId) =>
        ChatWallpaper.Effective(Settings?.GetWallpaper(threadId), AppPreferences.ChatWallpaper);

    public static void Set(long threadId, ChatWallpaper value)
    {
        // A photo that is no longer used is deleted; a new photo was already saved under the same name.
        if (value.Kind != WallpaperKind.File)
            WallpaperFiles.Delete(FileName(threadId));

        if (threadId == 0)
            AppPreferences.ChatWallpaper = value.Format();
        else
            Settings?.SetWallpaper(threadId, value.Format());
        Changed?.Invoke(threadId);
    }
}
