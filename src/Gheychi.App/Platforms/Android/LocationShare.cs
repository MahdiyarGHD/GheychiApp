using Android.Content;
using Gheychi.Core.Services;
using AndroidUri = global::Android.Net.Uri;

namespace Gheychi.App.Platforms.Android;

/// <summary>
/// Sends the user to the phone's map app to choose a place. The app knows nothing of where the phone is: the place comes back as a
/// text that the map app shares, and goes to the conversation that asked for it.
/// </summary>
internal static class LocationShare
{
    // On the disk: the phone may end the app while the map is open.
    private const string ThreadKey = "location_asked_by";
    private const string TimeKey = "location_asked_at";

    /// <summary>False when no app shows maps.</summary>
    public static bool Open(long threadId)
    {
        try
        {
            var intent = new Intent(Intent.ActionView, AndroidUri.Parse("geo:0,0?q=")).AddFlags(ActivityFlags.NewTask);
            (Platform.CurrentActivity ?? Platform.AppContext).StartActivity(intent);
        }
        catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
        {
            return false;
        }

        Preferences.Default.Set(ThreadKey, threadId);
        Preferences.Default.Set(TimeKey, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return true;
    }

    /// <summary>The conversation a text shared now is for; 0 when none asked for a place a moment ago. Once.</summary>
    public static long TakeAsker()
    {
        var threadId = Preferences.Default.Get(ThreadKey, 0L);
        if (threadId == 0)
            return 0;

        Preferences.Default.Remove(ThreadKey);
        return PlaceRequest.IsAnswered(Preferences.Default.Get(TimeKey, 0L), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ? threadId : 0;
    }
}
