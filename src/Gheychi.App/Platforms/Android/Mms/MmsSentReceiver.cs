using Android.App;
using Android.Content;
using Android.Telephony;
using Gheychi.Core.Mms;

namespace Gheychi.App.Platforms.Android.Mms;

// Declared in the manifest: Android can try for half an hour, and the app is often gone by then.
[BroadcastReceiver(
    Name = "com.evergreen.gheychiapp.MmsSentReceiver",
    Enabled = true,
    Exported = false)]
public sealed class MmsSentReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null || MmsTransport.FileOf(context, intent) is not { } file
            || intent.GetStringExtra(MmsTransport.ExtraTransactionId) is not { } transactionId)
            return;

        var storeId = intent.GetLongExtra(MmsTransport.ExtraStoreId, 0);
        var result = MmsSendResult.Of(
            (int)ResultCode, intent.GetIntExtra(SmsManager.ExtraMmsHttpStatus, 0), intent.GetByteArrayExtra(SmsManager.ExtraMmsData));

        // Only there when Android stored the message itself.
        var storedId = intent.GetStringExtra("uri") is { Length: > 0 } stored ? MmsStore.IdOf(global::Android.Net.Uri.Parse(stored)) : 0;

        var pending = GoAsync();
        Task.Run(() =>
        {
            try
            {
                MmsOutbox.OnAnswer(context, storeId, transactionId, file, result, storedId);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(MmsTransport.LogTag, $"Handling a send result failed: {ex.GetType().Name}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
