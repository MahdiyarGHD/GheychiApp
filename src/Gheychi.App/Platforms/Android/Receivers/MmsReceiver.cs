using Android.App;
using Android.Content;
using Gheychi.App.Platforms.Android.Mms;

namespace Gheychi.App.Platforms.Android.Receivers;

[BroadcastReceiver(
    Name = "com.evergreen.gheychiapp.MmsReceiver",
    Permission = "android.permission.BROADCAST_WAP_PUSH",
    Exported = true)]
[IntentFilter(
    ["android.provider.Telephony.WAP_PUSH_DELIVER"],
    DataMimeType = MmsType)]
public class MmsReceiver : BroadcastReceiver
{
    private const string MmsType = "application/vnd.wap.mms-message";

    public override void OnReceive(Context? context, Intent? intent)
    {
        // Android names this receiver itself, for every kind of push, so the filter above does not keep the others out.
        if (context is null || intent?.Action != "android.provider.Telephony.WAP_PUSH_DELIVER" || intent.Type != MmsType
            || intent.GetByteArrayExtra("data") is not { Length: > 0 } pdu)
            return;

        var subId = intent.GetIntExtra("subscription", -1);

        // As for an SMS: the system keeps no copy, so the process has to live until the message is stored.
        var pending = GoAsync();
        Task.Run(() =>
        {
            try
            {
                MmsDownloads.OnNotified(context, pdu, subId);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(MmsTransport.LogTag, $"MMS handling failed: {ex.GetType().Name}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
