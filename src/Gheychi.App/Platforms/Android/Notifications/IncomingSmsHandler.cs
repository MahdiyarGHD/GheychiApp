using Android.Content;
using Android.Provider;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.Services;
using Gheychi.Core.Notifications;
using Gheychi.Core.Services;
using Gheychi.Core.Spam;

namespace Gheychi.App.Platforms.Android.Notifications;

/// <summary>What happens to a received SMS: drop it if the sender is blocked; otherwise store it, move it to quarantine if it is spam, or tell the open screens and notify if the rules allow.</summary>
internal static class IncomingSmsHandler
{
    private static readonly TimeSpan SpamCheckBudget = TimeSpan.FromSeconds(4);

    // The system hands the message to every other app (the keyboard's and Google's code suggestions, the SMS Retriever
    // and User Consent APIs of other apps) only after the default SMS app has finished with it. A message that carries
    // a code is not held up for the spam model, which may still be loading.
    private static readonly TimeSpan CodeSpamCheckBudget = TimeSpan.FromMilliseconds(800);

    /// <param name="sentMillis">When the sender's carrier says it was sent (the PDU timestamp).</param>
    public static async Task HandleAsync(Context context, string address, string body, long sentMillis, int subId,
        Action<long> raiseReceived, Action<SpamMessage> raiseSpamReceived)
    {
        // Ordered by arrival, as the stock messaging app does: the carrier's clock can be minutes or hours off, which
        // put a new message before older ones and made the notification show an older message as the latest.
        var timestampMillis = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (IsBlocked(address))
            return;

        // Stored before anything slow or fallible: the system drops its own copy once the broadcast is handed over, so
        // a process killed or frozen mid-way (the spam model loading on a cold start) lost the message for good (#58).
        // Spam is taken back out of the inbox below; at worst it stays there.
        var row = Insert(context, address, body, timestampMillis, subId, sentMillis: sentMillis);
        if (row is null)
            global::Android.Util.Log.Error(SmsSendTracker.LogTag, "A received SMS could not be stored.");

        OtpCode? code = null;
        try
        {
            code = TextLinker.FindOtp(body);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(SmsSendTracker.LogTag, $"Looking for a code failed: {ex}");
        }

        var spam = await QuarantineIfSpamAsync(
            context, address, body, timestampMillis, subId, code is { IsConfident: true } ? CodeSpamCheckBudget : SpamCheckBudget);
        if (spam is not null && (row is null || Remove(context, row)))
        {
            MainThread.BeginInvokeOnMainThread(() => raiseSpamReceived(spam));
            return;
        }

        try
        {
            if (code is { Kind: OtpKind.DynamicPassword, IsConfident: true } dynamicPassword && AppPreferences.AutoCopyDynamicPassword)
                OtpClipboard.CopyWithFeedback(context, dynamicPassword.Code);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(SmsSendTracker.LogTag, $"Copying the code failed: {ex}");
        }

        var threadId = row is null ? 0 : ConversationReader.ReadThreadId(context, row);

        Announce(context, new IncomingMessage(threadId, address, body, timestampMillis, subId), raiseReceived);
    }

    /// <summary>Tells the open screens about a received message, SMS or MMS, and notifies if the rules allow.</summary>
    internal static void Announce(Context context, IncomingMessage message, Action<long> raiseReceived)
    {
        MainThread.BeginInvokeOnMainThread(() => raiseReceived(message.ThreadId));

        if (message.ThreadId > 0)
            Notify(context, message);
    }

    internal static void Notify(Context context, IncomingMessage message, bool silent = false)
    {
        try
        {
            var decision = IPlatformApplication.Current?.Services.GetService<NotificationPolicy>()?.Decide(message)
                           ?? NotificationDecision.Show;
            if (decision != NotificationDecision.Suppress)
                MessageNotifier.Show(context, message, silent || decision == NotificationDecision.Silent);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Message notification failed: {ex}");
        }
    }

    internal static bool IsBlocked(string address)
    {
        try
        {
            return IPlatformApplication.Current?.Services.GetService<IBlockedSenders>()?.IsBlocked(address) == true;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(SmsSendTracker.LogTag, $"Checking blocked senders failed: {ex}");
            return false;
        }
    }

    /// <summary>Takes a quarantined message back out of the inbox. False when it is still there.</summary>
    private static bool Remove(Context context, global::Android.Net.Uri row)
    {
        try
        {
            return context.ContentResolver?.Delete(row, null, null) > 0;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(SmsSendTracker.LogTag, $"Removing spam from the inbox failed: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Spam goes only to the app's own database, never to the system SMS store, so it cannot show up in the inbox,
    /// a conversation, search or a notification. Null when the message is not spam or could not be quarantined.
    /// </summary>
    private static async Task<SpamMessage?> QuarantineIfSpamAsync(Context context, string address, string body, long timestampMillis, int subId, TimeSpan budget)
    {
        try
        {
            var services = IPlatformApplication.Current?.Services;
            var detector = services?.GetService<SpamDetector>();
            var repository = services?.GetService<ISpamMessageRepository>();
            if (detector is null || repository is null)
                return null;

            var fromContact = ConversationReader.ReadContactName(context, address) is not null;
            var detection = detector.DetectAsync(address, body, fromContact);

            // Android kills the process when the receiver overruns its time, and an SMS not stored by then is lost.
            // When the model is still loading (first message after a cold start) the message goes to the inbox
            // instead; the load carries on, so the next message is checked.
            if (await Task.WhenAny(detection, Task.Delay(budget)) != detection)
            {
                System.Diagnostics.Debug.WriteLine("Spam check overran its budget; the message goes to the inbox.");
                return null;
            }

            if (await detection is not { } verdict)
                return null;

            var message = new SpamMessage(0, address, body,
                DateTimeOffset.FromUnixTimeMilliseconds(timestampMillis).LocalDateTime, subId,
                verdict.Score.Probability, verdict.Score.ModelVersion, verdict.Threshold);
            var id = await repository.AddAsync(message);
            if (id <= 0)
                return null;

            if (services?.GetService<ISpamStatsRepository>() is { } stats)
                await stats.AddAsync(SpamStats.From(message with { Id = id }));
            return message with { Id = id };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Spam check failed: {ex}");
            return null;
        }
    }

    /// <summary>Writes the message to the inbox and returns its thread id, or 0 when it could not be stored.</summary>
    internal static long Store(Context context, string address, string body, long timestampMillis, int subId, bool read = false, long sentMillis = 0) =>
        Insert(context, address, body, timestampMillis, subId, read, sentMillis) is { } row ? ConversationReader.ReadThreadId(context, row) : 0;

    private static global::Android.Net.Uri? Insert(Context context, string address, string body, long timestampMillis, int subId, bool read = false, long sentMillis = 0)
    {
        var values = new ContentValues();
        values.Put(Telephony.Sms.InterfaceConsts.Address, address);
        values.Put(Telephony.Sms.InterfaceConsts.Body, body);
        values.Put(Telephony.Sms.InterfaceConsts.Date, timestampMillis);
        if (sentMillis > 0)
            values.Put(Telephony.Sms.InterfaceConsts.DateSent, sentMillis);
        values.Put(Telephony.Sms.InterfaceConsts.Read, read ? 1 : 0);
        values.Put(Telephony.Sms.InterfaceConsts.Type, (int)SmsMessageType.Inbox);

        // Without sub_id the message is stored with no SIM, and replying/reacting to it later
        // falls back to SIM 1 — on a dual-SIM phone that sends from the wrong number.
        if (subId > 0)
            values.Put("sub_id", subId);

        try
        {
            var inboxUri = Telephony.Sms.Inbox.ContentUri;
            return inboxUri is null ? null : context.ContentResolver?.Insert(inboxUri, values);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error(SmsSendTracker.LogTag, $"SMS insert failed: {ex}");
            return null;
        }
    }
}
