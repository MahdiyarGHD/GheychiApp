using Android.App;
using Android.Content;
using Android.Telephony;

namespace Gheychi.App.Platforms.Android.Mms;

// Declared in the manifest: a download can take half an hour, and the app is often gone by then.
[BroadcastReceiver(
    Name = "com.evergreen.gheychiapp.MmsDownloadedReceiver",
    Enabled = true,
    Exported = false)]
public sealed class MmsDownloadedReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null || MmsTransport.FileOf(context, intent) is not { } file
            || intent.GetStringExtra(MmsTransport.ExtraLocation) is not { } location)
            return;

        var storeId = intent.GetLongExtra(MmsTransport.ExtraStoreId, 0);
        var subId = intent.GetIntExtra(MmsTransport.ExtraSubId, -1);
        var failure = ResultCode == Result.Ok ? 0 : (int)ResultCode;
        // Says more than Android's "HTTP failure", which is all the code is then.
        if (failure != 0 && intent.GetIntExtra(SmsManager.ExtraMmsHttpStatus, 0) is >= 300 and var status)
            failure = status;

        // Only there when the phone is set to store messages itself.
        var storedId = intent.GetStringExtra("uri") is { Length: > 0 } stored ? MmsStore.IdOf(global::Android.Net.Uri.Parse(stored)) : 0;

        var pending = GoAsync();
        Task.Run(() =>
        {
            try
            {
                MmsDownloads.OnAnswer(context, storeId, location, file, subId, failure, storedId);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(MmsTransport.LogTag, $"Handling a download failed: {ex.GetType().Name}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
