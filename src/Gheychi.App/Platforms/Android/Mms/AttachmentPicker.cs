using Android.App;
using Android.Content;
using Android.OS;
using Android.OS.Ext;
using Android.Provider;
using Gheychi.App.Localization;
using Gheychi.Core.Mms;
using AndroidUri = global::Android.Net.Uri;

namespace Gheychi.App.Platforms.Android.Mms;

public enum AttachmentSource { Gallery, Camera, File, Contact }

/// <summary>What the user picked, for <see cref="ViewModels.ChatAttachments.AddAsync(PickedAttachments)"/>, which has to follow at once: the right to read it ends with the activity.</summary>
/// <param name="Photo">The file the camera wrote.</param>
internal sealed record PickedAttachments(AttachmentSource Source, IReadOnlyList<AndroidUri> Uris, string? Photo = null);

/// <summary>
/// Android's own pickers, none of which needs a permission. The phone can end the app while one of them is open, the camera above
/// all; what was picked then waits for its conversation to be opened, see <see cref="TakeLeft"/>.
/// </summary>
internal static class AttachmentPicker
{
    private const int FirstRequestCode = 7305;

    private const string OpenKey = "mms_picker_open";

    // As in Resources/xml/file_paths.xml.
    private const string CameraFolder = "mms_camera";
    private static readonly TimeSpan KeepPhotosFor = TimeSpan.FromDays(1);

    private static TaskCompletionSource<PickedAttachments?>? _waiting;
    private static (long ThreadId, PickedAttachments Picked)? _left;

    /// <summary>
    /// Opens the picker. Null when the user took nothing, and when no app can do it, which is said here. On the main thread.
    /// </summary>
    /// <param name="threadId">The conversation, should the app be gone when the picker closes.</param>
    /// <param name="room">How many more can be attached, at least 1; see <see cref="ViewModels.ChatAttachments.Room"/>.</param>
    public static async Task<PickedAttachments?> PickAsync(AttachmentSource source, long threadId, int room)
    {
        if (Platform.CurrentActivity is not { } activity)
            return null;

        try
        {
            string? photo = null;
            Intent intent;
            switch (source)
            {
                case AttachmentSource.Gallery:
                    intent = Gallery(room);
                    break;
                case AttachmentSource.Camera:
                    photo = Path.Combine(CameraRoot, Guid.NewGuid().ToString("N") + ".jpg");
                    intent = Camera(activity, photo);
                    break;
                case AttachmentSource.Contact:
                    intent = new Intent(Intent.ActionPick).SetType(ContactsContract.CommonDataKinds.Phone.ContentType);
                    break;
                default:
                    intent = Documents("*/*");
                    break;
            }

            _waiting?.TrySetResult(null);
            var waiting = _waiting = new TaskCompletionSource<PickedAttachments?>(TaskCreationOptions.RunContinuationsAsynchronously);
            // On the disk before the picker opens.
            Preferences.Default.Set(OpenKey, $"{threadId}|{photo}");
            Preferences.Default.Flush();
            activity.StartActivityForResult(intent, FirstRequestCode + (int)source);
            return await waiting.Task;
        }
        // The second also when some library declared the camera permission and the user refused it.
        catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
        {
            _waiting = null;
            Ui.Toast.Show(LocalizationManager.Instance["Attach_NoApp"]);
            return null;
        }
        catch (Exception ex)
        {
            _waiting = null;
            global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Opening a picker failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>What was picked for this conversation while the app was gone; once. Ask when a chat opens.</summary>
    public static PickedAttachments? TakeLeft(long threadId)
    {
        if (_left is not { } left || left.ThreadId != threadId)
            return null;

        _left = null;
        return left.Picked;
    }

    /// <summary>Whether an address from a picker or the share sheet may be read.</summary>
    public static bool MayRead(AndroidUri uri) => SharedFile.MayRead(uri.Scheme, uri.Authority, Platform.AppContext.PackageName!);

    /// <summary>For the activity: false when the result is not from here.</summary>
    internal static bool OnResult(int requestCode, Result result, Intent? data)
    {
        var source = (AttachmentSource)(requestCode - FirstRequestCode);
        if (!Enum.IsDefined(source))
            return false;

        var open = Preferences.Default.Get(OpenKey, string.Empty).Split('|', 2);
        Preferences.Default.Remove(OpenKey);

        PickedAttachments? picked = null;
        if (result == Result.Ok)
        {
            if (source != AttachmentSource.Camera)
                picked = UrisOf(data) is { Count: > 0 } uris ? new PickedAttachments(source, uris) : null;
            // The camera says nothing about the file, and some say it is there when it is not.
            else if (open is [_, { Length: > 0 } photo] && new FileInfo(photo) is { Exists: true, Length: > 0 })
                picked = new PickedAttachments(source, [], photo);
        }

        if (_waiting is { } waiting)
        {
            _waiting = null;
            waiting.TrySetResult(picked);
        }
        else if (picked is not null && long.TryParse(open[0], out var threadId))
        {
            _left = (threadId, picked);
        }

        return true;
    }

    /// <summary>Removes photos nobody came back for.</summary>
    internal static void DeleteOldPhotos()
    {
        foreach (var photo in Directory.GetFiles(CameraRoot))
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(photo) > KeepPhotosFor)
                MmsFiles.Delete(photo);
        }
    }

    private static string CameraRoot =>
        Directory.CreateDirectory(Path.Combine(Platform.AppContext.CacheDir!.AbsolutePath, CameraFolder)).FullName;

    private static Intent Gallery(int room)
    {
        if (!HasPhotoPicker)
            return Documents("image/*");

        var intent = new Intent(MediaStore.ActionPickImages).SetType("image/*");
        // One is no valid number here: without it the picker gives one photo.
        if (room > 1 && Math.Min(room, MaxPicked) is > 1 and var most)
            intent.PutExtra(MediaStore.ExtraPickImagesMax, most);
        return intent;
    }

    // Google brought it, and the class that tells, to Android 11 and 12 with an update.
#pragma warning disable CA1416
    [System.Runtime.Versioning.SupportedOSPlatformGuard("android33.0")]
    private static bool HasPhotoPicker => OperatingSystem.IsAndroidVersionAtLeast(33)
        || (OperatingSystem.IsAndroidVersionAtLeast(30) && SdkExtensions.GetExtensionVersion((int)BuildVersionCodes.R) >= 2);
#pragma warning restore CA1416

    [System.Runtime.Versioning.SupportedOSPlatform("android33.0")]
    private static int MaxPicked => MediaStore.PickImagesMaxLimit;

    private static Intent Documents(string type) =>
        new Intent(Intent.ActionOpenDocument).AddCategory(Intent.CategoryOpenable)!.SetType(type)!.PutExtra(Intent.ExtraAllowMultiple, true);

    private static Intent Camera(Context c, string photo)
    {
        var uri = MmsFiles.UriOf(c, photo);
        var intent = new Intent(MediaStore.ActionImageCapture).PutExtra(MediaStore.ExtraOutput, uri);
        // The right to write goes with the clip, not with the extra.
        intent.ClipData = ClipData.NewRawUri(string.Empty, uri);
        return intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
    }

    // Pickers differ: one is in the data, several in the clip, and some give one in both.
    private static List<AndroidUri> UrisOf(Intent? data)
    {
        var uris = new List<AndroidUri>();
        if (data?.Data is { } single)
            uris.Add(single);
        for (var i = 0; i < (data?.ClipData?.ItemCount ?? 0); i++)
        {
            if (data!.ClipData!.GetItemAt(i)?.Uri is { } uri)
                uris.Add(uri);
        }

        return uris.Where(MayRead).DistinctBy(uri => uri.ToString()).ToList();
    }
}
