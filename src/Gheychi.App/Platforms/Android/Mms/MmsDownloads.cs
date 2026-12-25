using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Platforms.Android.Receivers;
using Gheychi.App.Services;
using Gheychi.Core.Mms;
using Gheychi.Core.Notifications;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>
/// A received multimedia message, from its announcement to the whole of it in the store. The row of the announcement stays until
/// the message is stored, and the carrier is told only after that: whenever the app ends in between, the message can be asked for again.
/// </summary>
internal static class MmsDownloads
{
    /// <summary>Failure of an answer without a readable message in it; also Android's own code for "could not be written".</summary>
    private const int NothingReadable = 5;

    // The texts for a request that came to nothing.
    private const string NoConnection = "Mms_ErrorNetwork";
    private const string NotDownloaded = "Mms_NotDownloaded";

    private static readonly object RecordLock = new();

    private static ISharedPreferences Records =>
        global::Android.App.Application.Context.GetSharedPreferences("gheychi_mms_downloads", FileCreationMode.Private)!;

    // The phone does not start again while the app runs.
    private static readonly Lazy<int> Boot = new(() =>
        Settings.Global.GetInt(global::Android.App.Application.Context.ContentResolver, Settings.Global.BootCount, 0));

    /// <summary>A push from the carrier. Off the main thread, and done within the few seconds a receiver has.</summary>
    public static void OnNotified(Context c, byte[] pdu, int subId)
    {
        var receivedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Reports about sent messages come the same way; they are no messages.
        if (MmsPdu.Decode(pdu, receivedMs) is not MmsNotification n)
            return;
        if (n.From is not null && IncomingSmsHandler.IsBlocked(n.From))
            return;

        if (subId < 0)
            subId = MmsSims.OnlyOne();
        var location = MmsConversation.Location(n.ContentLocation, n.TransactionId, MmsTransport.AppendsTransactionId(c, subId));

        var storeId = MmsStore.InsertNotification(c, n, location, subId, receivedMs);
        MmsStore.RemoveReplaced(c);
        // Announced again. What the app did not get to the first time, because it ended, it does now.
        if (storeId == 0)
            storeId = MmsStore.FindWaiting(c, n);

        var roaming = MmsSims.IsRoaming(c, subId);
        if (MmsStore.ReadWaiting(c, storeId) is not { } waiting)
        {
            // Downloaded already: the carrier would not repeat it if the answer had reached it.
            if (MmsStore.IsRetrieved(c, n) && (!roaming || AppPreferences.MmsDownloadRoaming))
                Answer(c, location, MmsPdu.EncodeNotifyResponse(n.TransactionId, retrieved: true), subId);
            return;
        }

        if (!waiting.Read && !Records.Contains(AnnouncedKey(storeId)))
        {
            var body = MmsConversation.Body(n.Subject, []);
            if (body.Length == 0)
                body = MmsText.Describe(new MmsContent(null, [], MmsDownloadState.Waiting));
            IncomingSmsHandler.Announce(
                c, new IncomingMessage(waiting.ThreadId, n.From ?? MmsConversation.UnknownSender, body, waiting.DateMs, subId, IsMms: true), SmsDeliverReceiver.RaiseSmsReceived);
            Records.Edit()!.PutBoolean(AnnouncedKey(storeId), true)!.Commit();
        }

        if (ReadRecord(storeId) is null)
        {
            if (MayDownload(roaming))
                Begin(c, storeId, byHand: false);
            else if (!roaming)
                Answer(c, location, MmsPdu.EncodeNotifyResponse(n.TransactionId, retrieved: false), subId);
        }

        MmsFiles.DeleteOld(c);
    }

    /// <summary>
    /// The user asks for a waiting message, whatever the settings say about roaming. Off the main thread.
    /// </summary>
    /// <returns>The key of the text that says why not; null when it is on its way, or here already.</returns>
    public static string? Start(Context c, long storeId)
    {
        try
        {
            return Begin(c, storeId, byHand: true);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Starting a download failed: {ex.GetType().Name}");
            return NotDownloaded;
        }
    }

    /// <summary>What a waiting message shows. Cheap enough to ask for every row.</summary>
    /// <param name="expiresAtMs">0 when unknown.</param>
    public static MmsDownloadState StateOf(long storeId, long expiresAtMs) =>
        MmsTransfer.StateOf(
            ReadRecord(storeId), expiresAtMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), SystemClock.ElapsedRealtime(), Boot.Value);

    /// <summary>Why the last download failed, as <see cref="MmsTransfer.Failure"/>; 0 when nothing is known.</summary>
    public static int FailureOf(long storeId) => ReadRecord(storeId)?.Failure ?? 0;

    /// <summary>Android's answer to a request, for <see cref="MmsDownloadedReceiver"/>.</summary>
    /// <param name="failure">0 when it says the message is in <paramref name="file"/>.</param>
    /// <param name="storedId">The row Android stored the message in, on a phone set to do so; 0 otherwise.</param>
    internal static void OnAnswer(Context c, long storeId, string location, string file, int subId, int failure, long storedId)
    {
        // A second answer, or one for a message that was deleted meanwhile; the store may have given its id to another one.
        if (MmsStore.ReadWaiting(c, storeId) is not { } waiting || waiting.Location != location)
        {
            MmsFiles.Delete(file);
            // Android took the announcement away itself. With the location a repeat is known, and gets the carrier its answer.
            if (storedId > 0 && MmsStore.SetLocation(c, storedId, location))
                MmsEvents.RaiseRowChanged(MmsStore.ThreadOf(c, storedId), storeId, storedId);
            return;
        }

        var message = failure == 0 ? MmsFiles.ReadDownload(file) : null;
        if (message is { Succeeded: true })
        {
            // A message that could not be stored keeps its file, and the next attempt starts there.
            if (Store(c, waiting, message, subId))
                MmsFiles.Delete(file);
            else
                Fail(waiting, NothingReadable);
            return;
        }

        MmsFiles.Delete(file);
        Fail(waiting, failure != 0 ? failure : message?.RetrieveStatus ?? NothingReadable);
    }

    /// <summary>The row is gone, or a new one took its id.</summary>
    internal static void Forget(long storeId) => Remove(KeyOf(storeId), SimKey(storeId), AnnouncedKey(storeId));

    /// <summary>The SIM a waiting message came with. The store may have no column for it, or refuse one that is not in the phone now.</summary>
    internal static void RememberSim(long storeId, int subId) => Records.Edit()!.PutInt(SimKey(storeId), subId)!.Commit();

    /// <summary>-1 when it is not known here either.</summary>
    internal static int SimOf(long storeId) => Records.GetInt(SimKey(storeId), -1);

    private static void Remove(params string[] keys)
    {
        lock (RecordLock)
        {
            if (!keys.Any(Records.Contains))
                return;

            var edit = Records.Edit()!;
            foreach (var key in keys)
                edit.Remove(key);
            edit.Commit();
        }
    }

    private static bool MayDownload(bool roaming) => AppPreferences.MmsAutoDownload && (!roaming || AppPreferences.MmsDownloadRoaming);

    private static string? Begin(Context c, long storeId, bool byHand)
    {
        if (MmsStore.ReadWaiting(c, storeId) is not { } waiting)
            return NotDownloaded;

        var subId = waiting.SubId >= 0 ? waiting.SubId
            : byHand ? MmsSims.Next(ReadRecord(storeId)?.SubId ?? -1)
            : MmsSims.OnlyOne();

        // The app may have ended after it stored the message, or after it was downloaded: neither is worth a second download.
        var stored = MmsStore.FindRetrieved(c, waiting);
        if (stored > 0)
        {
            MmsStore.Delete(c, storeId);
            RaiseReplaced(c, waiting, stored);
            if (waiting.TransactionId is { } id)
                Answer(c, waiting.Location, MmsPdu.EncodeNotifyResponse(id, retrieved: true), subId);
            return null;
        }

        lock (RecordLock)
        {
            var now = SystemClock.ElapsedRealtime();
            if (ReadRecord(storeId)?.IsRunning(MmsTransfer.DownloadLimit, now, Boot.Value) == true)
                return null;
            // Before the request: its answer can be faster than what follows it here.
            WriteRecord(storeId, new MmsTransfer(now, Boot.Value, byHand, SubId: subId));
        }

        // The carrier's settings may not have been loaded yet when the message was announced.
        var location = MmsConversation.Location(waiting.Location, waiting.TransactionId, MmsTransport.AppendsTransactionId(c, subId));
        if (location != waiting.Location && MmsStore.SetLocation(c, storeId, location))
            waiting = waiting with { Location = location };

        foreach (var file in MmsFiles.DownloadsOf(c, waiting.Location))
        {
            if (MmsFiles.ReadDownload(file) is not { Succeeded: true } message)
                continue;

            if (Store(c, waiting, message, subId))
            {
                MmsFiles.Delete(file);
                return null;
            }

            // It is the store that fails, on a full phone for example: the same message once more would not help.
            Fail(waiting, NothingReadable);
            return NotDownloaded;
        }

        if (!MmsTransport.Download(c, storeId, waiting.Location, subId))
        {
            // Not a failed download: nothing was asked for, so it still waits.
            Remove(KeyOf(storeId));
            return NoConnection;
        }

        MmsEvents.RaiseRowChanged(waiting.ThreadId, storeId, storeId);
        return null;
    }

    private static bool Store(Context c, MmsWaiting waiting, MmsRetrieved message, int subId)
    {
        // Read first: it goes with the row.
        var byHand = ReadRecord(waiting.Id)?.ByHand == true;
        // The announcement may name nobody, or somebody else.
        if (message.From is { } from && IncomingSmsHandler.IsBlocked(from))
        {
            if (!MmsStore.Delete(c, waiting.Id))
                return false;

            MmsEvents.RaiseRowChanged(waiting.ThreadId, waiting.Id, 0);
            RefreshIfShown(c, waiting);
        }
        else
        {
            var storeId = MmsStore.InsertRetrieved(c, message, waiting.Id, subId);
            if (storeId == 0)
                return false;

            RaiseReplaced(c, waiting, storeId);
        }

        // One fetched at once ends the announcement; one fetched later is acknowledged by the id it came with.
        var answer = byHand && message.TransactionId is { } id ? MmsPdu.EncodeAcknowledge(id)
            : waiting.TransactionId is { } announced ? MmsPdu.EncodeNotifyResponse(announced, retrieved: true)
            : null;
        if (answer is not null)
            Answer(c, waiting.Location, answer, subId);
        return true;
    }

    private static void Answer(Context c, string location, byte[] pdu, int subId) =>
        MmsTransport.SendQuietly(c, pdu, MmsTransport.LimitsFor(c, subId).NotifyThroughLocation ? location : null, subId);

    private static void Fail(MmsWaiting waiting, int failure)
    {
        global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Download of row {waiting.Id} failed: {failure}");
        lock (RecordLock)
        {
            WriteRecord(waiting.Id, (ReadRecord(waiting.Id) ?? new MmsTransfer(0, Boot.Value, ByHand: false)) with { Failure = failure });
        }

        MmsEvents.RaiseRowChanged(waiting.ThreadId, waiting.Id, waiting.Id);
    }

    /// <summary>Tells the screens and the notification, if it still shows, that the message took the place of its announcement.</summary>
    private static void RaiseReplaced(Context c, MmsWaiting waiting, long storeId)
    {
        var threadId = MmsStore.ThreadOf(c, storeId) is > 0 and var stored ? stored : waiting.ThreadId;
        var moved = threadId != waiting.ThreadId;
        if (moved)
        {
            MmsEvents.RaiseRowChanged(waiting.ThreadId, waiting.Id, 0);
            MmsEvents.RaiseRowChanged(threadId, 0, storeId);
        }
        else
        {
            MmsEvents.RaiseRowChanged(threadId, waiting.Id, storeId);
        }

        RefreshIfShown(c, waiting);
        // It was announced in another conversation, and nobody has seen it in this one.
        if (moved && ConversationReader.CountUnread(c, threadId) > 0)
        {
            var sender = MmsStore.Addresses(c, [storeId]).GetValueOrDefault(storeId) ?? waiting.Sender ?? MmsConversation.UnknownSender;
            IncomingSmsHandler.Notify(c, new IncomingMessage(threadId, sender, MmsText.Describe(new MmsContent(null, [])), waiting.DateMs, waiting.SubId, IsMms: true), silent: true);
        }
    }

    private static void RefreshIfShown(Context c, MmsWaiting waiting)
    {
        try
        {
            // Dismissed, or never shown because the chat was open: it was announced once, and that is enough.
            if (MessageNotifier.IsShown(c, waiting.ThreadId))
                MessageNotifier.Refresh(c, waiting.ThreadId, waiting.Sender ?? MmsConversation.UnknownSender, waiting.SubId);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Refreshing the notification failed: {ex.GetType().Name}");
        }
    }

    private static MmsTransfer? ReadRecord(long storeId) => MmsTransfer.FromSetting(Records.GetString(KeyOf(storeId), null));

    // Written at once: the app may be gone right after it.
    private static void WriteRecord(long storeId, MmsTransfer transfer) =>
        Records.Edit()!.PutString(KeyOf(storeId), transfer.ToSetting())!.Commit();

    private static string KeyOf(long storeId) => "d" + storeId;
    private static string SimKey(long storeId) => "s" + storeId;
    private static string AnnouncedKey(long storeId) => "a" + storeId;
}
