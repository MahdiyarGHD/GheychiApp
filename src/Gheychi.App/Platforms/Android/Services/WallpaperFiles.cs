using Android.Content;
using Android.Graphics;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

namespace Gheychi.App.Platforms.Android.Services;

/// <summary>Chat wallpaper photos: picked with the system photo picker, kept scaled down in the app's files.</summary>
internal static class WallpaperFiles
{
    private static readonly Dictionary<string, Bitmap?> Cache = [];

    private static string Folder => System.IO.Path.Combine(Platform.AppContext.FilesDir!.AbsolutePath, "wallpapers");

    public static Task<global::Android.Net.Uri?> PickAsync()
    {
        var done = new TaskCompletionSource<global::Android.Net.Uri?>();
        void OnPicked(global::Android.Net.Uri? uri)
        {
            MainActivity.WallpaperPicked -= OnPicked;
            done.TrySetResult(uri);
        }

        try
        {
            if (Platform.CurrentActivity is not { } activity)
                return Task.FromResult<global::Android.Net.Uri?>(null);

            // The photo picker needs no storage permission; before Android 13 the document picker does the same.
            var intent = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? new Intent(global::Android.Provider.MediaStore.ActionPickImages)
                : new Intent(Intent.ActionGetContent).SetType("image/*").AddCategory(Intent.CategoryOpenable);
            MainActivity.WallpaperPicked += OnPicked;
            activity.StartActivityForResult(intent, MainActivity.WallpaperPickRequestCode);
        }
        catch (Exception ex)
        {
            MainActivity.WallpaperPicked -= OnPicked;
            System.Diagnostics.Debug.WriteLine($"Opening the photo picker failed: {ex}");
            done.TrySetResult(null);
        }

        return done.Task;
    }

    /// <summary>Decodes the picked image no bigger than the screen and stores it as a JPEG.</summary>
    public static Task<bool> SaveAsync(global::Android.Net.Uri uri, string name) => Task.Run(() =>
    {
        try
        {
            var resolver = Platform.AppContext.ContentResolver!;
            var metrics = Platform.AppContext.Resources!.DisplayMetrics!;
            var limit = Math.Max(metrics.WidthPixels, metrics.HeightPixels);

            var bounds = new BitmapFactory.Options { InJustDecodeBounds = true };
            using (var probe = resolver.OpenInputStream(uri))
                BitmapFactory.DecodeStream(probe, null, bounds);

            var sample = 1;
            while (Math.Max(bounds.OutWidth, bounds.OutHeight) / (sample * 2) >= limit)
                sample *= 2;

            using var input = resolver.OpenInputStream(uri);
            using var decoded = BitmapFactory.DecodeStream(input, null, new BitmapFactory.Options { InSampleSize = sample });
            if (decoded is null)
                return false;

            Directory.CreateDirectory(Folder);
            using (var output = File.Create(System.IO.Path.Combine(Folder, name)))
                decoded.Compress(global::Android.Graphics.Bitmap.CompressFormat.Jpeg!, 85, output);
            lock (Cache)
                Cache.Remove(name);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Saving the wallpaper failed: {ex}");
            return false;
        }
    });

    public static Bitmap? Load(string name)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(name, out var cached))
                return cached;
        }

        Bitmap? bitmap = null;
        try
        {
            var path = System.IO.Path.Combine(Folder, name);
            if (File.Exists(path))
                bitmap = new Bitmap(path);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the wallpaper failed: {ex}");
        }

        lock (Cache)
            Cache[name] = bitmap;
        return bitmap;
    }

    public static void Delete(string name)
    {
        lock (Cache)
            Cache.Remove(name);
        try
        {
            File.Delete(System.IO.Path.Combine(Folder, name));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Deleting the wallpaper failed: {ex}");
        }
    }
}
