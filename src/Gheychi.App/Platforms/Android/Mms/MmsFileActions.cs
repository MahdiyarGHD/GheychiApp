using System.Globalization;
using Android.Content;
using Android.Provider;
using Android.Webkit;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.Core.Mms;
using AndroidUri = global::Android.Net.Uri;
using IParcelable = global::Android.OS.IParcelable;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>
/// What can be done with an attachment outside the app. Other apps get a copy in a cache folder, one file at a time and to
/// read only. When something could not be done the caller says so: it gets false, or the text for it where there are more reasons
/// than one.
/// </summary>
internal static class MmsFileActions
{
    // As in Resources/xml/file_paths.xml.
    private const string Folder = "mms_shared";
    private const string AppFolder = "Gheychi";

    private const string NoApp = "Mms_OpenFailed";
    private const string NotRead = "Mms_ReadFailed";

    // The app that got a copy may still be reading it: a mail that is written later, for one.
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(1);

    /// <summary>Shows it in the app for its type. What could install or run something goes to the share sheet instead.</summary>
    /// <returns>The key of the text that says why not; null when it is open.</returns>
    public static async Task<string?> OpenAsync(MmsAttachment file)
    {
        if (SharedFile.MayRun(TypeOf(file), NameOf(file)))
            return await ShareAsync([file]);

        // On a full phone there is no room for the copy, which no other app would help with.
        if (await TryAsync(() => Copy(file)) is not { } uri)
            return NotRead;

        return Start(new Intent(Intent.ActionView).SetDataAndType(uri, TypeOf(file)).AddFlags(ActivityFlags.GrantReadUriPermission)) ? null : NoApp;
    }

    /// <returns>As <see cref="OpenAsync"/>.</returns>
    public static async Task<string?> ShareAsync(IReadOnlyList<MmsAttachment> files)
    {
        if (files.Count == 0 || await TryAsync(() => files.Select(Copy).ToList()) is not { } uris)
            return NotRead;

        var types = files.Select(TypeOf).Distinct().ToList();
        var type = types.Count == 1 ? types[0] : types.All(t => t.StartsWith("image/", StringComparison.Ordinal)) ? "image/*" : "*/*";
        var send = new Intent(uris.Count == 1 ? Intent.ActionSend : Intent.ActionSendMultiple).SetType(type);
        if (uris.Count == 1)
            send.PutExtra(Intent.ExtraStream, uris[0]);
        else
            send.PutParcelableArrayListExtra(Intent.ExtraStream, uris.ToArray<IParcelable>());

        // The right to read goes with the clip, not with the extra.
        var clip = ClipData.NewRawUri(string.Empty, uris[0])!;
        foreach (var uri in uris.Skip(1))
            clip.AddItem(new ClipData.Item(uri));
        send.ClipData = clip;
        send.AddFlags(ActivityFlags.GrantReadUriPermission);
        return Start(Intent.CreateChooser(send, (string?)null)!) ? null : NoApp;
    }

    /// <summary>
    /// A photo goes to the gallery where Android lets an app add one without a permission; everything else, and a photo before
    /// Android 10, to a place the user picks. Throws <see cref="OperationCanceledException"/> when they pick none.
    /// </summary>
    public static async Task<bool> SaveAsync(MmsAttachment file)
    {
        if (file.Kind == MmsAttachmentKind.Photo && OperatingSystem.IsAndroidVersionAtLeast(29))
            return await AddToGalleryAsync(file) is not null;

        try
        {
            var name = file.Kind == MmsAttachmentKind.Photo ? NewPhotoName(file) : NameOf(file);
            if (await BackupFiles.PickNewAsync(name, TypeOf(file)) is not { } uri)
                throw new OperationCanceledException();

            return await TryAsync(() =>
            {
                // Truncated: the user may have chosen to replace a longer file.
                Write(file, uri, "wt");
                return uri;
            }) is not null;
        }
        catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
        {
            return false;
        }
    }

    /// <summary>Opens Android's own form for a new contact, filled in; nothing is saved before the user does it there.</summary>
    public static Task<bool> SaveContactAsync(ContactCard card)
    {
        var insert = new Intent(ContactsContract.Intents.Insert.Action).SetType(ContactsContract.RawContacts.ContentType);
        if (card.Name.Length > 0)
            insert.PutExtra(ContactsContract.Intents.Insert.Name, card.Name);

        string[] fields = [ContactsContract.Intents.Insert.Phone, ContactsContract.Intents.Insert.SecondaryPhone, ContactsContract.Intents.Insert.TertiaryPhone];
        foreach (var (field, number) in fields.Zip(card.Numbers))
            insert.PutExtra(field, number);

        // The form has names for three numbers only.
        var more = new List<IParcelable>();
        foreach (var number in card.Numbers.Skip(fields.Length))
        {
            var row = new ContentValues();
            row.Put(ContactsContract.IDataColumns.Mimetype, ContactsContract.CommonDataKinds.Phone.ContentItemType);
            row.Put(ContactsContract.CommonDataKinds.Phone.Number, number);
            more.Add(row);
        }
        if (more.Count > 0)
            insert.PutParcelableArrayListExtra(ContactsContract.Intents.Insert.Data, more);

        return Task.FromResult(Start(insert));
    }

    /// <summary>Removes the copies no app needs any more. Off the main thread.</summary>
    public static void DeleteOldCopies()
    {
        try
        {
            var root = new DirectoryInfo(Root);
            if (!root.Exists)
                return;

            foreach (var copy in root.GetDirectories())
            {
                if (DateTime.UtcNow - copy.LastWriteTimeUtc > KeepFor)
                    copy.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again the next time.
        }
    }

    private static string Root => Path.Combine(Platform.AppContext.CacheDir!.AbsolutePath, Folder);

    // In a folder of its own: the other app shows the file's name, and two files may have the same.
    private static AndroidUri Copy(MmsAttachment file)
    {
        DeleteOldCopies();
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, Guid.NewGuid().ToString("N"))).FullName, NameOf(file));
        using (var output = File.Create(path))
            CopyTo(file, output);
        return MmsFiles.UriOf(Platform.AppContext, path);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private static Task<AndroidUri?> AddToGalleryAsync(MmsAttachment file) => TryAsync(() =>
    {
        var store = Platform.AppContext.ContentResolver!;
        var row = new ContentValues();
        row.Put(MediaStore.IMediaColumns.DisplayName, NewPhotoName(file));
        row.Put(MediaStore.IMediaColumns.MimeType, TypeOf(file));
        row.Put(MediaStore.IMediaColumns.RelativePath, global::Android.OS.Environment.DirectoryPictures + "/" + AppFolder);
        // Until it is whole, other apps do not see it.
        row.Put(MediaStore.IMediaColumns.IsPending, 1);
        var uri = store.Insert(MediaStore.Images.Media.GetContentUri(MediaStore.VolumeExternalPrimary)!, row) ?? throw new IOException();
        try
        {
            Write(file, uri, "w");
            row.Clear();
            row.Put(MediaStore.IMediaColumns.IsPending, 0);
            if (store.Update(uri, row, null, null) == 0)
                throw new IOException();
            return uri;
        }
        catch
        {
            store.Delete(uri, null, null);
            throw;
        }
    });

    private static void Write(MmsAttachment file, AndroidUri to, string mode)
    {
        using var output = Platform.AppContext.ContentResolver!.OpenOutputStream(to, mode) ?? throw new IOException();
        CopyTo(file, output);
        output.Flush();
    }

    private static void CopyTo(MmsAttachment file, Stream output)
    {
        using var input = Platform.AppContext.ContentResolver!.OpenInputStream(AndroidUri.Parse($"content://mms/part/{file.PartId}")!)
            ?? throw new IOException();
        input.CopyTo(output);
    }

    // The sender's name says nothing in a gallery, and one that is taken 32 times is refused.
    private static string NewPhotoName(MmsAttachment file) =>
        SharedFile.NameOf($"{AppFolder}_{DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)}", ExtensionOf(TypeOf(file)));

    private static string NameOf(MmsAttachment file) => SharedFile.NameOf(file.Name, ExtensionOf(TypeOf(file)));

    private static string? ExtensionOf(string type) => MimeTypeMap.Singleton?.GetExtensionFromMimeType(type);

    // A type that says nothing is taken from the name.
    private static string TypeOf(MmsAttachment file)
    {
        var type = SharedFile.TypeOf(file.ContentType);
        if (type != SharedFile.UnknownType)
            return type;

        var extension = Path.GetExtension(SharedFile.NameOf(file.Name, null)).TrimStart('.').ToLowerInvariant();
        return MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension)
            ?? (file.Kind == MmsAttachmentKind.Photo ? "image/jpeg" : type);
    }

    private static async Task<T?> TryAsync<T>(Func<T> work) where T : class
    {
        try
        {
            return await Task.Run(work);
        }
        catch (Exception ex)
        {
            // Only the kind: the text of some of these has the file's address or name.
            global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Handing over an attachment failed: {ex.GetType().Name}");
            return null;
        }
    }

    private static bool Start(Intent intent)
    {
        try
        {
            (Platform.CurrentActivity ?? Platform.AppContext).StartActivity(intent.AddFlags(ActivityFlags.NewTask));
            return true;
        }
        catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
        {
            return false;
        }
    }
}
