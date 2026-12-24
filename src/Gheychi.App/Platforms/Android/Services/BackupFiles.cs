using Android.Content;
using Gheychi.Core.Backup;

namespace Gheychi.App.Platforms.Android.Services;

/// <summary>Backup files, placed and found with the system's own file picker, which needs no storage permission.</summary>
internal static class BackupFiles
{
    public static Task<global::Android.Net.Uri?> PickNewAsync(string name, string type = "application/octet-stream") =>
        PickAsync(new Intent(Intent.ActionCreateDocument).SetType(type).PutExtra(Intent.ExtraTitle, name));

    public static Task<global::Android.Net.Uri?> PickExistingAsync() =>
        PickAsync(new Intent(Intent.ActionOpenDocument).SetType("*/*"));

    public static Task WriteAsync(global::Android.Net.Uri uri, byte[] file) => Task.Run(() =>
    {
        // Truncated: the user may have chosen to replace a longer file.
        using var output = Platform.AppContext.ContentResolver?.OpenOutputStream(uri, "wt")
            ?? throw new IOException("The backup file could not be opened.");
        output.Write(file);
        output.Flush();
    });

    /// <summary>Throws a <see cref="BackupException"/> before reading any further when the file is not a backup.</summary>
    public static Task<byte[]> ReadAsync(global::Android.Net.Uri uri) => Task.Run(() =>
    {
        using var input = Platform.AppContext.ContentResolver?.OpenInputStream(uri)
            ?? throw new IOException("The backup file could not be opened.");
        var header = new byte[BackupFile.HeaderSize];
        var length = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        BackupFile.IsEncrypted(header.AsSpan(0, length));

        using var file = new MemoryStream();
        file.Write(header);
        input.CopyTo(file);
        return file.ToArray();
    });

    private static Task<global::Android.Net.Uri?> PickAsync(Intent intent)
    {
        if (Platform.CurrentActivity is not { } activity)
            return Task.FromResult<global::Android.Net.Uri?>(null);

        var done = new TaskCompletionSource<global::Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPicked(global::Android.Net.Uri? uri)
        {
            MainActivity.BackupFilePicked -= OnPicked;
            done.TrySetResult(uri);
        }

        MainActivity.BackupFilePicked += OnPicked;
        try
        {
            activity.StartActivityForResult(intent.AddCategory(Intent.CategoryOpenable), MainActivity.BackupFileRequestCode);
        }
        catch
        {
            MainActivity.BackupFilePicked -= OnPicked;
            throw;
        }

        return done.Task;
    }
}
