using Android.App;
using Android.Content;
using Android.OS;
using Android.Telephony;
using Gheychi.Core.Mms;
using AndroidUri = global::Android.Net.Uri;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>
/// Hands messages to Android's own MMS service, which does the networking. The answer comes to a receiver, also after the app
/// was closed, and may never come. Off the main thread: the call can wait some seconds for the service.
/// </summary>
internal static class MmsTransport
{
    /// <summary>Tag of the log lines about multimedia messages: <c>adb logcat -s Gheychi.Mms</c>. They name no number, address or text.</summary>
    public const string LogTag = "Gheychi.Mms";

    // What an answer carries besides the name of its file, which is its data (see FileOf).
    public const string ExtraStoreId = "com.evergreen.gheychiapp.MMS_STORE_ID";
    public const string ExtraLocation = "com.evergreen.gheychiapp.MMS_LOCATION";
    public const string ExtraTransactionId = "com.evergreen.gheychiapp.MMS_TRANSACTION_ID";
    public const string ExtraSubId = "com.evergreen.gheychiapp.MMS_SUB_ID";

    private const string FileScheme = "gheychi-mms";

    /// <summary>What the carrier of the SIM allows; Android's defaults where it says nothing, or the SIM is not in the phone.</summary>
    public static MmsLimits LimitsFor(Context c, int subId)
    {
        var standard = new MmsLimits();
        if (ConfigFor(c, subId) is not { } config)
            return standard;

        // Every default is given: an empty bundle would read as "MMS off, 0 bytes".
        var bytes = config.GetInt(SmsManager.MmsConfigMaxMessageSize, 0);
        var recipients = config.GetInt(SmsManager.MmsConfigRecipientLimit, 0);
        return new MmsLimits(
            config.GetBoolean(SmsManager.MmsConfigMmsEnabled, standard.Enabled),
            // It is also how much is copied from another app, so a nonsense value may not be without end.
            bytes > 0 ? Math.Min(bytes, MmsPdu.MaxPduBytes) : standard.MaxMessageBytes,
            recipients > 0 ? recipients : standard.MaxRecipients,
            config.GetInt(SmsManager.MmsConfigMessageTextMaxSize, standard.MaxTextBytes),
            config.GetInt(SmsManager.MmsConfigSubjectMaxLength, standard.MaxSubjectChars),
            config.GetBoolean(SmsManager.MmsConfigNotifyWapMmscEnabled, standard.NotifyThroughLocation));
    }

    /// <summary>Whether the carrier leaves the message's id off the address it is downloaded from.</summary>
    public static bool AppendsTransactionId(Context c, int subId) =>
        ConfigFor(c, subId)?.GetBoolean(SmsManager.MmsConfigAppendTransactionId, false) == true;

    /// <summary>Asks for a waiting message. False when that was not possible; otherwise <see cref="MmsDownloadedReceiver"/> gets the answer.</summary>
    public static bool Download(Context c, long storeId, string location, int subId)
    {
        string? file = null;
        try
        {
            if (ManagerFor(c, subId) is not { } manager)
                return false;

            file = MmsFiles.NewDownload(c, location);
            var answer = new Intent(c, typeof(MmsDownloadedReceiver));
            answer.PutExtra(ExtraLocation, location);
            manager.DownloadMultimediaMessage(c, location, MmsFiles.UriOf(c, file), null, AnswerTo(c, answer, file, storeId, subId));
            return true;
        }
        catch (Exception ex)
        {
            return GiveUp("Asking for a message", ex, file);
        }
    }

    /// <summary>
    /// Sends an encoded message. False when it was not handed over, and so did not go out; otherwise <see cref="MmsSentReceiver"/>
    /// gets the answer and deletes the file.
    /// </summary>
    public static bool Send(Context c, long storeId, string transactionId, byte[] pdu, int subId)
    {
        var answer = new Intent(c, typeof(MmsSentReceiver));
        answer.PutExtra(ExtraTransactionId, transactionId);
        return HandOver(c, pdu, null, subId, file => AnswerTo(c, answer, file, storeId, subId));
    }

    /// <summary>
    /// Tells the carrier what became of a received message (M-NotifyResp, M-Acknowledge). Nobody waits for the answer and it is
    /// not repeated: with mobile data off, every try can make Android ask the user to turn it on.
    /// </summary>
    /// <param name="location">Where to; null for the carrier's usual address.</param>
    public static void SendQuietly(Context c, byte[] pdu, string? location, int subId) => HandOver(c, pdu, location, subId, _ => null);

    /// <summary>The file a request was made with, from the intent of its answer.</summary>
    public static string? FileOf(Context c, Intent answer) =>
        answer.Data is { Scheme: FileScheme, SchemeSpecificPart: { Length: > 0 } name } ? MmsFiles.PathOf(c, name) : null;

    private static bool HandOver(Context c, byte[] pdu, string? location, int subId, Func<string, PendingIntent?> answerTo)
    {
        string? file = null;
        try
        {
            if (ManagerFor(c, subId) is not { } manager)
                return false;

            // The service refuses everything when the carrier's size is 0 or less, which the app takes for "not said".
            Bundle? overrides = null;
            if (manager.CarrierConfigValues is { } config && config.GetInt(SmsManager.MmsConfigMaxMessageSize, 1) <= 0)
            {
                overrides = new Bundle();
                overrides.PutInt(SmsManager.MmsConfigMaxMessageSize, new MmsLimits().MaxMessageBytes);
            }

            file = MmsFiles.WriteOutgoing(c, pdu);
            manager.SendMultimediaMessage(c, MmsFiles.UriOf(c, file), location, overrides, answerTo(file));
            return true;
        }
        catch (Exception ex)
        {
            return GiveUp("Handing over a message", ex, file);
        }
    }

    private static PendingIntent AnswerTo(Context c, Intent answer, string file, long storeId, int subId)
    {
        // Two pending intents that differ only in their extras are one: the first message would get the answer of the second.
        answer.SetData(AndroidUri.FromParts(FileScheme, Path.GetFileName(file), null));
        answer.PutExtra(ExtraStoreId, storeId);
        answer.PutExtra(ExtraSubId, subId);

        // Mutable: Android adds the carrier's reply and the HTTP status to it.
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            flags |= PendingIntentFlags.Mutable;
        return PendingIntent.GetBroadcast(c, 0, answer, flags)!;
    }

    private static bool GiveUp(string what, Exception ex, string? file)
    {
        // Only the kind of error: its text can hold the address.
        global::Android.Util.Log.Warn(LogTag, $"{what} failed: {ex.GetType().Name}");
        if (file is not null)
            MmsFiles.Delete(file);
        return false;
    }

    private static Bundle? ConfigFor(Context c, int subId)
    {
        try
        {
            return ManagerFor(c, subId)?.CarrierConfigValues;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(LogTag, $"Reading the carrier's settings failed: {ex.GetType().Name}");
            return null;
        }
    }

    // Null for a SIM that is not in the phone, which must not even be asked about: Android 7 to 9 can open a system dialog for
    // it, and up to 10 a request gets no answer at all.
    private static SmsManager? ManagerFor(Context c, int subId)
    {
        if (!MmsSims.IsActive(subId))
            return null;

#pragma warning disable CA1422
        return OperatingSystem.IsAndroidVersionAtLeast(31)
            ? (c.GetSystemService(Java.Lang.Class.FromType(typeof(SmsManager))) as SmsManager)?.CreateForSubscriptionId(subId)
            : SmsManager.GetSmsManagerForSubscriptionId(subId);
#pragma warning restore CA1422
    }
}
