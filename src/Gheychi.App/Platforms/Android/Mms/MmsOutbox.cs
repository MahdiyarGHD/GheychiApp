using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Telephony;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Platforms.Android.Receivers;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.ViewModels;
using Gheychi.Core.Mms;
using Gheychi.Core.Scheduling;
using Gheychi.Core.Services;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>What became of a send, as far as the message box has to know.</summary>
/// <param name="IsAccepted">All of it is in the conversation, and the attachments are not the caller's any more. Otherwise nothing changed.</param>
/// <param name="Notice">Why not, for the user.</param>
/// <param name="HandedOver">Ends when Android has all of it; what the carrier says comes later still. Never fails.</param>
internal sealed record MmsSendOutcome(bool IsAccepted, string? Notice, Task HandedOver);

/// <summary>
/// Sends what is more than a text to one person. Everything is prepared, then stored in the outbox, and only when all of it is
/// there handed over, message by message. A <see cref="MmsSendJob"/> on the disk says how far that came: what was not handed over
/// when the app ended is shown as failed at the next start, and nothing goes out a second time unless the user asks for it.
/// </summary>
internal static class MmsOutbox
{
    // Codes of SmsManager, for what the app finds out before Android does.
    private const int InactiveSim = 10;
    private const int MmsDisabled = 12;
    private const int TooBig = 13;
    private const int NotStored = 32;
    private const int Stopped = -2;

    // One send at a time is made ready: several large photos in memory at once are too much for a small phone.
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly object AnswerLock = new();

    // The phone does not start again while the app runs.
    private static readonly Lazy<int> Boot = new(() =>
        Settings.Global.GetInt(global::Android.App.Application.Context.ContentResolver, Settings.Global.BootCount, 0));

    private static readonly Lazy<Task> Recovery = new(() => Task.Run(() => RecoverAsync(Platform.AppContext)));

    private static ISharedPreferences Records =>
        global::Android.App.Application.Context.GetSharedPreferences("gheychi_mms_sends", FileCreationMode.Private)!;

    private static IScheduledSendStore Jobs => IPlatformApplication.Current!.Services.GetRequiredService<IScheduledSendStore>();
    private static IDraftStore Drafts => IPlatformApplication.Current!.Services.GetRequiredService<IDraftStore>();
    private static ISmsService Sms => IPlatformApplication.Current!.Services.GetRequiredService<ISmsService>();

    /// <summary>Where the attachments of drafts, waiting messages and those being sent are. Not in the phone's backup, like the messages.</summary>
    public static string Attachments => Path.Combine(Platform.AppContext.NoBackupFilesDir!.AbsolutePath, "mms", "attachments");

    /// <summary>
    /// Sends the message box's content. When it is accepted the folder is gone and the draft that named it too; the box has only to
    /// be cleared. When not, nothing is stored and the notice says why.
    /// </summary>
    public static Task<MmsSendOutcome> SendAsync(
        Context c, IReadOnlyList<string> to, string? text, AttachmentFolder? folder, int subId, long threadId) =>
        RunAsync(c, new ScheduledMessage(
            Guid.NewGuid().ToString("N"), threadId, ScheduledMessage.AddressOf(to), text ?? string.Empty, subId,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), IsDelay: false, folder?.Id), isClaimed: false);

    /// <summary>
    /// Sends a message that was waiting, after <see cref="IScheduledSendStore.Claim"/> gave it. Nobody may be looking, so one that
    /// cannot go out is left in the conversation as failed, with the reason.
    /// </summary>
    public static Task<MmsSendOutcome> SendWaitingAsync(Context c, ScheduledMessage message) => RunAsync(c, message, isClaimed: true);

    /// <summary>
    /// Sends a failed or unconfirmed message once more: the same row, with its own SIM. False when it is neither, when some of it is
    /// lost, or when that SIM is not in the phone.
    /// </summary>
    public static Task<bool> RetryAsync(Context c, long storeId) => Task.Run(async () =>
    {
        await Recovery.Value;
        await Gate.WaitAsync();
        try
        {
            if (MmsStore.ReadOutgoing(c, storeId) is not { } row
                || MmsStore.ReadArchived(c, storeId) is not { Recipients.Count: > 0, Parts.Count: > 0 } message
                || message.Parts.Any(p => p.Data.Length == 0)
                || MmsRecipients.ToSend(message.Recipients) is not { } to)
                return false;

            // Never another one than its own. When nobody knows that any more, only a phone with a single SIM leaves no doubt.
            var subId = row.SubId > 0 || MmsSims.IsActive(row.SubId) ? row.SubId : MmsSims.OnlyOne();
            if (!MmsSims.IsActive(subId))
                return false;

            var transactionId = MmsTransactionId.Next(row.TransactionId);
            lock (AnswerLock)
            {
                // An answer to the last attempt may have come just now.
                if (MmsStore.ReadOutgoing(c, storeId) is not { } latest || latest.TransactionId != row.TransactionId || !MayRetry(c, latest))
                    return false;

                // What the last attempt left would make this one unconfirmed from the start.
                RemoveRecord(transactionId);
                if (!MmsStore.Reopen(c, storeId, transactionId))
                    return false;
            }

            SmsFailureStore.Clear(MmsRowId.FromStore(storeId));
            MmsEvents.RaiseRowChanged(row.ThreadId, storeId, storeId);
            HandOver(c, row with { TransactionId = transactionId }, to, message.Subject, message.Parts, subId);
            return true;
        }
        catch (Exception ex)
        {
            Warn("Sending a message again", ex);
            return false;
        }
        finally
        {
            Gate.Release();
        }
    });

    /// <summary>For the SIM a message with this one named goes out with.</summary>
    public static MmsLimits LimitsFor(Context c, int subId) => MmsTransport.LimitsFor(c, SimFor(subId));

    /// <summary>What the carrier allows and the app can say before anything is stored; null when it can go.</summary>
    /// <param name="names">Of the attachments, in the order of the plan's items.</param>
    public static string? NoticeOf(OutgoingPlanResult plan, MmsLimits limits, IReadOnlyList<string> names) => plan.Refusal switch
    {
        OutgoingRefusal.MmsOff => Text("Attach_MmsOff"),
        OutgoingRefusal.TooManyPeople => Text("Attach_TooManyPeople", LocalizedNumbers.Number(limits.MaxRecipients)),
        OutgoingRefusal.ItemTooBig => TooBigNotice(plan.Item >= 0 ? names[plan.Item] : Text("Attach_MmsLabel"), limits),
        _ => null
    };

    public static string TooBigNotice(string name, MmsLimits limits) => Text("Attach_TooBig", name, ChatMessage.SizeText(limits.MaxMessageBytes));

    /// <summary>
    /// Once each time the app runs: shows what the last run did not get to as failed, and deletes attachments nobody owns. Any send
    /// waits for it. Off the main thread by itself.
    /// </summary>
    public static Task CleanUpAsync() => Recovery.Value;

    /// <summary>Whether a message in the outbox is one nobody will answer for any more. Cheap enough to ask for every row.</summary>
    public static bool IsUnconfirmed(string? transactionId, long dateMs, long nowMs) =>
        transactionId is not null && ReadRecord(transactionId) is { } record
            ? !record.IsRunning(MmsTransfer.SendLimit, SystemClock.ElapsedRealtime(), Boot.Value)
            : nowMs - dateMs > MmsTransfer.SendLimit.TotalMilliseconds;

    /// <summary>Android's answer, for <see cref="MmsSentReceiver"/>. It can come late, and after the user sent the message again.</summary>
    /// <param name="storedId">The row Android stored the message in itself; 0 for none.</param>
    internal static void OnAnswer(Context c, long storeId, string transactionId, string file, MmsSendResult result, long storedId)
    {
        MmsFiles.Delete(file);
        // The app has a row for it already.
        if (storedId > 0 && storedId != storeId)
            MmsStore.Delete(c, storedId);

        lock (AnswerLock)
        {
            // The user may have deleted it, and the store given its id to another.
            if (MmsStore.ReadOutgoing(c, storeId) is not { TransactionId: { } current } row
                || MmsTransactionId.MessageOf(current) != MmsTransactionId.MessageOf(transactionId))
                return;

            var exposedId = MmsRowId.FromStore(storeId);
            if (result.State == MmsSendState.Sent && row.Box != MmsStore.BoxSent)
            {
                // Also from an earlier attempt: it went out, whatever becomes of the later one.
                var values = new ContentValues();
                values.Put("resp_st", 128);
                if (result.MessageId is not null)
                    values.Put("m_id", result.MessageId);
                if (!MmsStore.SetBox(c, storeId, MmsStore.BoxSent, values))
                    return;

                RemoveRecord(current);
                SmsFailureStore.Clear(exposedId);
            }
            else if (current != transactionId || row.Box != MmsStore.BoxOutbox)
            {
                return;
            }
            else if (result.State == MmsSendState.Failed)
            {
                Fail(c, row, result.Failure);
                return;
            }
            else
            {
                Log(storeId, result.Failure);
                WriteRecord(current, (ReadRecord(current) ?? new MmsTransfer(0, Boot.Value, ByHand: false)) with { Failure = result.Failure });
            }

            MmsEvents.RaiseRowChanged(row.ThreadId, storeId, storeId);
        }
    }

    private sealed record Prepared(OutgoingKind Kind, string? Text, List<MmsPart> Parts);

    private static Task<MmsSendOutcome> RunAsync(Context c, ScheduledMessage message, bool isClaimed) => Task.Run(async () =>
    {
        await Recovery.Value;
        await Gate.WaitAsync();
        try
        {
            message = message with { SubId = SimFor(message.SubId) };
            var to = MmsRecipients.ToSend(message.Recipients);
            if (to is not null)
                message = message with { Address = ScheduledMessage.AddressOf(to) };
            var (ready, notice) = to is null ? ([], Text("Mms_ErrorRecipient")) : Prepare(c, message, isRefused: false);
            if (notice is not null)
            {
                if (isClaimed)
                    await StoreFailedAsync(c, new MmsSendJob(message), notice);
                return Refused(notice);
            }

            var job = new MmsSendJob(message);
            // A claimed one the disk did not take stays as it is there: not sent yet, and nothing here may say otherwise.
            if (!Jobs.Save(job) || await StoreAsync(c, job, ready) is not { } rows)
            {
                // A claimed one stays a job, with its attachments, for the next start.
                if (!isClaimed)
                    Jobs.Finish(message.Id);
                return Refused(Text("Mms_ErrorStore"));
            }

            return new MmsSendOutcome(true, null, Task.Run(() => HandOverAllAsync(c, message, ready, rows)));
        }
        catch (Exception ex)
        {
            Warn("Sending", ex);
            var job = Jobs.Sending().FirstOrDefault(j => j.Message.Id == message.Id) ?? new MmsSendJob(message);
            // Stored already, and its attachments may be gone: it stays in the conversation as failed.
            if (isClaimed || job.IsStored)
            {
                await SettleAsync(c, message.Id, Text("Mms_ErrorStore"));
                return job.IsStored ? new MmsSendOutcome(true, null, Task.CompletedTask) : Refused(Text("Mms_ErrorStore"));
            }

            Discard(c, job);
            Jobs.Finish(message.Id);
            return Refused(Text("Mms_ErrorStore"));
        }
        finally
        {
            Gate.Release();
        }
    });

    private static MmsSendOutcome Refused(string notice) => new(false, notice, Task.CompletedTask);

    /// <summary>
    /// Everything that goes out, read, made small enough and in the form it is stored in. Nothing is stored yet, so whatever is wrong
    /// with it can still be said.
    /// </summary>
    /// <param name="isRefused">
    /// It will be stored as failed: no limit of the carrier applies, and what cannot be read is there without content, which
    /// <see cref="RetryAsync"/> does not send.
    /// </param>
    private static (List<Prepared> Messages, string? Notice) Prepare(Context c, ScheduledMessage message, bool isRefused)
    {
        var folder = message.Attachments is { } id ? AttachmentFolder.Open(Attachments, id) : null;
        if (message.Attachments is not null && folder is null)
            return ([], Text("Attach_Failed"));

        var to = message.Recipients;
        var items = folder?.Items ?? [];
        var sizes = new List<long>();
        foreach (var item in items)
        {
            var size = OutgoingPlan.CanShrink(item) ? PhotoFitter.SmallestSize(folder!.PathOf(item)) : item.Size;
            if (size == 0 && OutgoingPlan.CanShrink(item) && !isRefused)
                return ([], Text("Attach_Failed"));
            sizes.Add(size);
        }

        var limits = MmsTransport.LimitsFor(c, message.SubId);
        var plan = OutgoingPlan.Build(message.Text, items, sizes, limits, to.Count);
        // The user gets it back as it was, in as few messages as possible that can go out later.
        if (isRefused && plan.Refusal != OutgoingRefusal.None)
            plan = OutgoingPlan.Build(message.Text, items, sizes, new MmsLimits(MaxMessageBytes: limits.MaxMessageBytes), to.Count);
        var isAnySize = isRefused && plan.Refusal != OutgoingRefusal.None;
        if (isAnySize)
        {
            var all = limits.MaxMessageBytes + 4L * message.Text.Length + sizes.Sum();
            plan = OutgoingPlan.Build(message.Text, items, sizes, new MmsLimits(MaxMessageBytes: (int)Math.Min(int.MaxValue / 2, all)), to.Count);
        }

        if (NoticeOf(plan, limits, items.Select(i => i.Name).ToList()) is { } refusal)
            return ([], refusal);

        var ready = new List<Prepared>();
        foreach (var part in plan.Messages)
        {
            if (part.Kind == OutgoingKind.Sms)
            {
                var text = part.Text ?? ContactCard.AllFromVCard(File.ReadAllBytes(folder!.PathOf(items[part.Items[0]]))).FirstOrDefault()?.ToSmsText();
                if (text is null)
                    return ([], Text("Attach_Failed"));
                ready.Add(new Prepared(OutgoingKind.Sms, text, []));
                continue;
            }

            var budget = part.PhotoBudget;
            var photos = part.Items.Count(i => OutgoingPlan.CanShrink(items[i]) && sizes[i] > 0);
            while (true)
            {
                var parts = new List<MmsPart>();
                foreach (var i in part.Items)
                {
                    var item = items[i];
                    var path = folder!.PathOf(item);
                    if (!OutgoingPlan.CanShrink(item))
                        parts.Add(new MmsPart(SharedFile.TypeOf(item.ContentType), item.Name, null, File.ReadAllBytes(path)));
                    else if ((sizes[i] == 0 ? [] : PhotoFitter.Fit(path, budget) ?? (isRefused ? PhotoFitter.Fit(path, int.MaxValue) : null)) is { } photo)
                        parts.Add(new MmsPart("image/jpeg", Path.ChangeExtension(item.Name, ".jpg"), null, photo));
                    else
                        return ([], Text("Attach_Failed"));
                }

                parts = MmsLayout.Arrange(part.Text, parts);
                // The carrier's limit is for the message as it travels.
                var over = MmsPdu.EncodeSend(new MmsSendRequest(MmsTransactionId.First(message.Id, 0), to, null, parts)).Length - limits.MaxMessageBytes;
                if (over <= 0 || isAnySize || (isRefused && (photos == 0 || budget <= 0)))
                {
                    ready.Add(new Prepared(OutgoingKind.Mms, part.Text, parts));
                    break;
                }

                if (photos == 0)
                    return ([], TooBigNotice(part.Items.Count > 0 ? items[part.Items[0]].Name : Text("Attach_MmsLabel"), limits));
                budget -= over / photos + 1;
            }
        }

        // Nothing was attached any more, and there is no text.
        return ready.Count > 0 ? (ready, null) : ([], Text("Attach_Failed"));
    }

    /// <summary>
    /// Puts all messages of a job in the store, and only then takes the attachments from the disk: from here on the store has them.
    /// Null when it refused one; then none is left there to be sent.
    /// </summary>
    private static async Task<List<long>?> StoreAsync(Context c, MmsSendJob job, List<Prepared> ready)
    {
        var message = job.Message;
        // Of an attempt the app or the store ended before: none was handed over.
        foreach (var old in MmsStore.FindOutgoing(c, MmsTransactionId.Prefix(message.Id)))
            MmsStore.Delete(c, old.Id);

        var rows = new List<long>();
        foreach (var (i, part) in ready.Index())
        {
            var isSms = part.Kind == OutgoingKind.Sms;
            var row = isSms
                ? await Sms.QueueOutgoingAsync(message.Address, part.Text!, message.SubId, message.ThreadId)
                : MmsStore.InsertOutgoing(c, message.Recipients, part.Parts, message.SubId, message.ThreadId, MmsTransactionId.First(message.Id, i));
            if (row > 0 && isSms)
                job = job with { SmsRows = [.. job.SmsRows ?? [], row] };
            if (row <= 0 || (isSms && !Jobs.Save(job)))
            {
                Discard(c, job);
                return null;
            }

            rows.Add(row);

            // Before Android 9 the store gives a deleted row's id to the next one.
            SmsFailureStore.Clear(isSms ? row : MmsRowId.FromStore(row));
        }

        if (!Jobs.Save(job with { IsStored = true }))
        {
            Discard(c, job);
            return null;
        }

        ReleaseAttachments(message);
        if (ready is [{ Kind: OutgoingKind.Sms }, ..])
        {
            RaiseSmsStored(message.ThreadId);
        }
        else
        {
            foreach (var row in rows)
                MmsEvents.RaiseRowChanged(ThreadOf(c, row, message), 0, row);
        }

        return rows;
    }

    private static async Task HandOverAllAsync(Context c, ScheduledMessage message, List<Prepared> ready, List<long> rows)
    {
        try
        {
            var job = new MmsSendJob(message, IsStored: true);
            foreach (var (i, part) in ready.Index())
            {
                if (part.Kind == OutgoingKind.Sms)
                {
                    // Before the call: one that may have gone out is never shown as not sent.
                    if (!Jobs.Save(job with { SmsRows = rows[(i + 1)..] }))
                    {
                        Jobs.Save(job with { SmsRows = rows[i..] });
                        throw new IOException();
                    }

                    // Deleted while the ones before it went out.
                    if (ConversationReader.ReadThreadId(c, SmsUri(rows[i])) == 0)
                        continue;

                    // It is with the radio long before that. The row follows the result by itself; waiting keeps the order.
                    var sent = Sms.SendSmsAsync(message.Address, part.Text!, message.SubId, rows[i]);
                    await Task.WhenAny(sent, Task.Delay(SmsHeadStart));
                }
                else
                {
                    var row = new MmsOutgoing(rows[i], ThreadOf(c, rows[i], message), MmsStore.BoxOutbox, MmsTransactionId.First(message.Id, i), message.SubId);
                    HandOver(c, row, message.Recipients, null, part.Parts, message.SubId);
                }
            }

            Jobs.Finish(message.Id);
        }
        catch (Exception ex)
        {
            Warn("Handing over", ex);
            await SettleAsync(c, message.Id, Text("Mms_ErrorStore"));
        }

        if (ready is [{ Kind: OutgoingKind.Sms }, ..])
            RaiseSmsStored(message.ThreadId);
    }

    private static readonly TimeSpan SmsHeadStart = TimeSpan.FromSeconds(4);

    private static void HandOver(
        Context c, MmsOutgoing row, IReadOnlyList<string> to, string? subject, IReadOnlyList<MmsPart> parts, int subId)
    {
        var pdu = MmsPdu.EncodeSend(new MmsSendRequest(row.TransactionId!, to, subject, parts));
        var limits = MmsTransport.LimitsFor(c, subId);
        var failure = !MmsSims.IsActive(subId) ? InactiveSim
            : !limits.Enabled ? MmsDisabled
            : pdu.Length > limits.MaxMessageBytes ? TooBig
            : 0;
        if (failure == 0)
        {
            // Others went out before it, and the user may have deleted it meanwhile.
            if (MmsStore.ReadOutgoing(c, row.Id) is not { Box: MmsStore.BoxOutbox } now || now.TransactionId != row.TransactionId)
                return;

            // Before the request: its answer can be faster than what follows it here, and the app can end right after it.
            // Without the record the next start would take it for one that never went out.
            if (!WriteRecord(row.TransactionId!, new MmsTransfer(SystemClock.ElapsedRealtime(), Boot.Value, ByHand: false, SubId: subId)))
                failure = NotStored;
            else if (MmsTransport.Send(c, row.Id, row.TransactionId!, pdu, subId))
                return;
            else
                failure = 1;
        }

        Fail(c, row, failure);
    }

    private static void Fail(Context c, MmsOutgoing row, int failure, string? notice = null)
    {
        lock (AnswerLock)
        {
            // An earlier attempt may have turned out to be sent.
            if (MmsStore.ReadOutgoing(c, row.Id)?.Box == MmsStore.BoxOutbox)
                SetFailed(c, row, failure, notice);
        }
    }

    private static void SetFailed(Context c, MmsOutgoing row, int failure, string? notice)
    {
        Log(row.Id, failure);
        ContentValues? values = null;
        if (failure is >= 129 and <= 255)
        {
            values = new ContentValues();
            values.Put("resp_st", failure);
        }

        if (!MmsStore.SetBox(c, row.Id, MmsStore.BoxFailed, values))
            return;

        if ((notice ?? ReasonOf(c, failure, row.SubId)) is { } reason)
            SmsFailureStore.Record(c, MmsRowId.FromStore(row.Id), 0, reason);
        if (row.TransactionId is { } id)
            RemoveRecord(id);
        MmsEvents.RaiseRowChanged(row.ThreadId, row.Id, row.Id);
    }

    private static void FailSms(Context c, IEnumerable<long> rows, string notice)
    {
        foreach (var row in rows)
        {
            SmsFailureStore.Record(c, row, 0, notice);
            AndroidSmsService.UpdateOutgoingState(c, row, ok: false, onlyIfPending: true);
        }
    }

    /// <summary>Null where nobody can say why.</summary>
    private static string? ReasonOf(Context c, int failure, int subId) => failure switch
    {
        3 or 8 or 11 => Text("Mms_ErrorNetwork"),
        2 or 7 => Text("Mms_ErrorSettings"),
        9 or InactiveSim => Text("Mms_ErrorSim"),
        MmsDisabled => Text("Attach_MmsOff"),
        TooBig => TooBigNotice(Text("Attach_MmsLabel"), MmsTransport.LimitsFor(c, subId)),
        NotStored => Text("Mms_ErrorStore"),
        Stopped => Text("Mms_ErrorStopped"),
        >= 129 => Text("Mms_ErrorCarrier"),
        _ => null
    };

    /// <summary>
    /// Leaves a message that does not go out in its conversation, to be sent again by hand. When its attachments are lost, it is there
    /// without them, and an empty one says so.
    /// </summary>
    private static async Task StoreFailedAsync(Context c, MmsSendJob job, string notice)
    {
        var message = job.Message with { SubId = SimFor(job.Message.SubId) };
        job = job with { Message = message };
        var (ready, problem) = Prepare(c, message, isRefused: true);
        if (problem is not null)
        {
            var text = string.IsNullOrWhiteSpace(message.Text) ? null : message.Text;
            ready = [new Prepared(OutgoingKind.Mms, text, MmsLayout.Arrange(text, [new MmsPart(SharedFile.UnknownType, null, null, [])]))];
        }

        // Those that go as SMS are the same every time, and the ones of the last attempt stay.
        var isSms = ready is [{ Kind: OutgoingKind.Sms }, ..];
        if (await StoreAsync(c, job, isSms ? ready.Skip(job.SmsRows?.Count ?? 0).ToList() : ready) is not { } rows)
            return;

        FailSms(c, (job.SmsRows ?? []).Concat(isSms ? rows : []), notice);
        foreach (var row in MmsStore.FindOutgoing(c, MmsTransactionId.Prefix(message.Id)))
            Fail(c, row, 0, notice);

        Jobs.Finish(job.Message.Id);
    }

    private static async Task RecoverAsync(Context c)
    {
        try
        {
            MmsStore.RemoveUnfinishedOutgoing(c);
            foreach (var job in Jobs.Interrupted())
            {
                try
                {
                    await RecoverAsync(c, job, Text("Mms_ErrorStopped"));
                }
                catch (Exception ex)
                {
                    // Tried again at the next start.
                    Warn("Taking up an interrupted send", ex);
                }
            }

            // The app ended after the message was put aside and before its draft was removed.
            foreach (var message in Jobs.GetAll())
                ReleaseDraft(message.Attachments);

            var inUse = Drafts.GetAll().Select(d => d.Attachments)
                .Concat(Jobs.GetAll().Select(m => m.Attachments))
                .Concat(Jobs.Sending().Select(j => j.Message.Attachments))
                // Once more: an undone message goes back the other way.
                .Concat(Drafts.GetAll().Select(d => d.Attachments))
                .OfType<string>().ToHashSet();
            AttachmentFolder.DeleteUnused(Attachments, inUse, DateTime.UtcNow);
            AttachmentPicker.DeleteOldPhotos();
            MmsFiles.DeleteOld(c);
            RemoveOldRecords(c);
        }
        catch (Exception ex)
        {
            Warn("Cleaning up", ex);
        }
    }

    /// <summary>For an undone message that could not become a draft again: it is left in its conversation as failed.</summary>
    internal static Task LeaveFailedAsync(ScheduledMessage message) => Task.Run(async () =>
    {
        await Recovery.Value;
        await SettleAsync(Platform.AppContext, message.Id, Text("Attach_Failed"));
    });

    // Nobody works on it any more: what the next start would do with it, now. Should that fail as well, the next start does it.
    private static async Task SettleAsync(Context c, string jobId, string notice)
    {
        try
        {
            if (Jobs.Sending().FirstOrDefault(j => j.Message.Id == jobId) is { } job)
                await RecoverAsync(c, job, notice);
        }
        catch (Exception ex)
        {
            Warn("Leaving a message as failed", ex);
        }
    }

    private static async Task RecoverAsync(Context c, MmsSendJob job, string notice)
    {
        var message = job.Message;
        if (job.IsStored)
        {
            // Those with a record may have been handed over; without an answer they become unconfirmed.
            foreach (var row in MmsStore.FindOutgoing(c, MmsTransactionId.Prefix(message.Id)))
            {
                if (row.Box == MmsStore.BoxOutbox && row.TransactionId is { } id && ReadRecord(id) is null)
                    Fail(c, row, Stopped, notice);
            }

            FailSms(c, job.SmsRows ?? [], notice);
            ReleaseAttachments(message);
            Jobs.Finish(message.Id);
        }
        else if (Drafts.Get(message.ThreadId) is { } draft && job.IsBackIn(draft))
        {
            Jobs.Finish(message.Id);
        }
        else
        {
            await StoreFailedAsync(c, job, notice);
        }
    }

    private static void ReleaseAttachments(ScheduledMessage message)
    {
        ReleaseDraft(message.Attachments);
        try
        {
            if (message.Attachments is { } id)
                AttachmentFolder.Open(Attachments, id)?.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nobody names it any more, so a later start deletes it.
        }
    }

    /// <summary>Removes the draft that named these attachments: somebody else owns them now, and its text with them.</summary>
    internal static void ReleaseDraft(string? folderId)
    {
        if (folderId is not null)
            Drafts.Remove(Drafts.GetAll().Where(d => d.Attachments == folderId).Select(d => d.ThreadId).ToList());
    }

    // None of it was handed over, and whoever has the content still has all of it.
    private static void Discard(Context c, MmsSendJob job)
    {
        foreach (var row in MmsStore.FindOutgoing(c, MmsTransactionId.Prefix(job.Message.Id)))
            MmsStore.Delete(c, row.Id);
        foreach (var row in job.SmsRows ?? [])
            c.ContentResolver!.Delete(SmsUri(row), null, null);
        Jobs.Save(job with { SmsRows = null });
    }

    private static global::Android.Net.Uri SmsUri(long row) => ContentUris.WithAppendedId(Telephony.Sms.ContentUri!, row)!;

    private static bool MayRetry(Context c, MmsOutgoing row) => row.Box == MmsStore.BoxFailed
        || (row.Box == MmsStore.BoxOutbox && MmsStore.ReadOne(c, row.Id)?.IsUnconfirmed == true);

    /// <summary>A real SIM where the conversation names none, when there is one to choose.</summary>
    private static int SimFor(int subId)
    {
        if (subId > 0 || MmsSims.IsActive(subId))
            return subId;

        var standard = SubscriptionManager.DefaultSmsSubscriptionId;
        return MmsSims.IsActive(standard) ? standard : MmsSims.OnlyOne() is >= 0 and var only ? only : subId;
    }

    // Its people can have another conversation than the one it was written in, when that was deleted.
    private static long ThreadOf(Context c, long storeId, ScheduledMessage message) =>
        MmsStore.ThreadOf(c, storeId) is > 0 and var threadId ? threadId : message.ThreadId;

    private static void RaiseSmsStored(long threadId) =>
        MainThread.BeginInvokeOnMainThread(() => NotificationActionReceiver.RaiseThreadsChanged(threadId));

    private static MmsTransfer? ReadRecord(string transactionId) => MmsTransfer.FromSetting(Records.GetString(MmsTransactionId.MessageOf(transactionId), null));

    // Written at once: the app may be gone right after it.
    private static bool WriteRecord(string transactionId, MmsTransfer transfer) =>
        Records.Edit()!.PutString(MmsTransactionId.MessageOf(transactionId), transfer.ToSetting())!.Commit();

    private static void RemoveRecord(string transactionId) => Records.Edit()!.Remove(MmsTransactionId.MessageOf(transactionId))!.Commit();

    // Of messages that were deleted, or answered while the app ended.
    private static void RemoveOldRecords(Context c)
    {
        if (Records.All is not { Count: > 0 } records)
            return;

        var needed = MmsStore.FindOutgoing(c, string.Empty).Select(r => r.TransactionId).OfType<string>().Select(MmsTransactionId.MessageOf).ToHashSet();
        var edit = Records.Edit()!;
        foreach (var key in records.Keys.Where(key => !needed.Contains(key) && ReadRecord(key)?.IsRunning(MmsTransfer.SendLimit, SystemClock.ElapsedRealtime(), Boot.Value) != true))
            edit.Remove(key);
        edit.Commit();
    }

    private static string Text(string key, params object[] values) =>
        values.Length == 0 ? LocalizationManager.Instance[key] : string.Format(LocalizationManager.Instance[key], values);

    private static void Log(long storeId, int failure) =>
        global::Android.Util.Log.Warn(MmsTransport.LogTag, $"Sending row {storeId} failed: {failure}");

    // Only the kind of error: its text can hold numbers and names.
    private static void Warn(string what, Exception ex) =>
        global::Android.Util.Log.Warn(MmsTransport.LogTag, $"{what} failed: {ex.GetType().Name}");
}
