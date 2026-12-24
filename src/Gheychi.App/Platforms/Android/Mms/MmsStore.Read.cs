using Android.Content;
using Android.Database;
using Gheychi.Core.Mms;
using Gheychi.Core.Models;
using Gheychi.Core.Services;

namespace Gheychi.App.Platforms.Android.Mms;

// Reading, marking and removing. Rows come out as the app's own messages, under the ids of MmsRowId. Methods that say they
// throw leave it to their caller to go on with the SMS alone; the others give nothing instead.
internal static partial class MmsStore
{
    // What a chat shows: sent (128), announced (130) and received (132) messages. Delivery and read reports are rows of
    // the same table, and a draft of another SMS app would look like a message that was sent.
    private static readonly string Shown = $"m_type IN ({TypeSent}, {TypeWaiting}, {TypeRetrieved}) AND msg_box <> {BoxDraft}";

    private static readonly string Unread = $"read = 0 AND msg_box = {BoxInbox} AND {Shown}";

    // The same total order as the SMS side, see MessageMerge.
    private const string NewestFirst = "date DESC, _id DESC";

    private const int IdsPerQuery = 400;

    private static readonly string[] RowColumns =
        ["_id", "thread_id", "date", "msg_box", "read", "m_type", "sub", "sub_cs", "exp", "m_size", "tr_id"];

    private static readonly global::Android.Net.Uri AllParts = global::Android.Net.Uri.Parse("content://mms/part")!;

    private static volatile bool _hasAny;
    private static int _cleanedUp;

    private readonly record struct Row(
        long Id, long ThreadId, long DateMs, int Box, bool Read, int Type, string? Subject, long ExpiresAtMs, long Size, string? TransactionId, int SubId);

    /// <summary>
    /// Whether the store holds any MMS: all a phone that never got one pays, one row looked for in an empty table. Only
    /// yes is remembered, so the first message that arrives is seen by the next read.
    /// </summary>
    public static bool HasAny(Context c)
    {
        if (_hasAny)
            return true;

        try
        {
            using var cursor = c.ContentResolver?.Query(Messages, ["_id"], null, null, "_id LIMIT 1");
            return _hasAny = cursor is not null && cursor.MoveToFirst();
        }
        catch (Exception ex)
        {
            Warn("Looking for MMS", ex);
            return false;
        }
    }

    /// <summary>
    /// One conversation, newest first. With <paramref name="textOnly"/> nothing is opened: no senders, contacts or sizes.
    /// </summary>
    /// <param name="notBeforeMs">Older messages are left out: a page full of newer SMS has no place for them.</param>
    public static List<SmsMessage> ReadPage(Context c, long threadId, int? limit, SmsPageCursor? olderThan, CancellationToken token,
        long notBeforeMs = 0, bool textOnly = false)
    {
        if (!HasAny(c))
            return [];

        try
        {
            var where = $"thread_id = {threadId}";
            if (olderThan is { } cursor)
            {
                var below = MessageMerge.ToStore(cursor);
                where += $" AND (date < {below.BeforeSeconds} OR (date = {below.SameSecond} AND _id < {below.BelowStoreId}))";
            }

            if (notBeforeMs > 0)
                where += $" AND date >= {notBeforeMs / 1000}";

            var messages = Read(c, where, token, limit);
            return textOnly ? messages : Open(c, messages, token);
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Warn("Reading a conversation", ex);
            return [];
        }
    }

    public static SmsMessage? ReadOne(Context c, long storeId)
    {
        try
        {
            return Open(c, Read(c, $"_id = {storeId}", CancellationToken.None), CancellationToken.None).FirstOrDefault();
        }
        catch (Exception ex)
        {
            Warn("Reading a message", ex);
            return null;
        }
    }

    /// <summary>The same rows as <see cref="ReadPage"/> gives for the whole conversation.</summary>
    public static List<ThreadTextRow> ReadTextRows(Context c, long threadId, CancellationToken token) =>
        ReadPage(c, threadId, null, null, token, textOnly: true).ConvertAll(m => new ThreadTextRow(m.Id, DateMsOf(m), m.Body));

    /// <summary>The newest message of every conversation that has one, with what its preview needs. Throws when the store gives no answer.</summary>
    public static Dictionary<long, SmsMessage> NewestByThread(Context c, CancellationToken token)
    {
        // Once each time the app runs: the last time may have ended halfway.
        if (Interlocked.Exchange(ref _cleanedUp, 1) == 0)
            RemoveReplaced(c);

        var ids = new Dictionary<long, long>();
        using (var cursor = Query(c, Messages, ["thread_id", "_id"], Shown, NewestFirst))
        {
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                var threadId = cursor.GetLong(0);
                if (threadId > 0 && !ids.ContainsKey(threadId))
                    ids[threadId] = cursor.GetLong(1);
            }
        }

        var newest = new Dictionary<long, SmsMessage>(ids.Count);
        foreach (var chunk in ids.Values.Chunk(IdsPerQuery))
        {
            foreach (var message in Read(c, $"_id IN ({string.Join(",", chunk)})", token))
                newest[message.ThreadId] = ForPreview(c, message);
        }

        return newest;
    }

    // A contact's preview is its name, which is inside the file. Of several attachments only the number is said.
    private static SmsMessage ForPreview(Context c, SmsMessage message) =>
        message.Body.Length == 0 && message.Mms!.Attachments is [{ Kind: MmsAttachmentKind.Contact } contact]
            ? message with { Mms = message.Mms with { Attachments = [Open(c, contact)] } }
            : message;

    /// <summary>The newest unread messages of a conversation, newest first, with what their previews need.</summary>
    public static List<SmsMessage> ReadUnread(Context c, long threadId, int limit)
    {
        if (!HasAny(c))
            return [];

        try
        {
            return Read(c, $"thread_id = {threadId} AND {Unread}", CancellationToken.None, limit).ConvertAll(m => ForPreview(c, m));
        }
        catch (Exception ex)
        {
            Warn("Reading the unread messages", ex);
            return [];
        }
    }

    public static int CountUnread(Context c, long threadId)
    {
        if (!HasAny(c))
            return 0;

        try
        {
            using var cursor = Query(c, Messages, ["_id"], $"thread_id = {threadId} AND {Unread}", null);
            return cursor.Count;
        }
        catch (Exception ex)
        {
            Warn("Counting the unread messages", ex);
            return 0;
        }
    }

    /// <summary>Throws when the store gives no answer.</summary>
    public static Dictionary<long, int> UnreadByThread(Context c)
    {
        var counts = new Dictionary<long, int>();
        using var cursor = Query(c, Messages, ["thread_id"], Unread, null);
        while (cursor.MoveToNext())
        {
            var threadId = cursor.GetLong(0);
            counts[threadId] = counts.GetValueOrDefault(threadId) + 1;
        }

        return counts;
    }

    /// <summary>Who the other side of each message is: the sender of a received one, the first recipient of a sent one.</summary>
    public static Dictionary<long, string> Addresses(Context c, IEnumerable<long> storeIds)
    {
        var addresses = new Dictionary<long, string>();
        try
        {
            foreach (var chunk in storeIds.Chunk(IdsPerQuery))
            {
                // The provider only lists addresses message by message; asked for as a column, one query gives a page's.
                // shortcut: without the SMS role, from Android 13 a subquery is refused and senders stay unknown.
                using var cursor = Query(c, Messages,
                    ["_id", $"(SELECT a.address FROM addr a WHERE a.msg_id = pdu._id AND a.type = CASE pdu.msg_box WHEN {BoxInbox} THEN {AddressFrom} ELSE {AddressTo} END "
                        + $"AND a.address <> '{MmsConversation.Self}' ORDER BY a._id LIMIT 1)"],
                    $"_id IN ({string.Join(",", chunk)})", null);
                while (cursor.MoveToNext())
                {
                    if (MmsConversation.SubjectFromStore(cursor.GetString(1), Utf8) is { } address)
                        addresses[cursor.GetLong(0)] = address;
                }
            }
        }
        catch (Exception ex)
        {
            Warn("Reading the senders", ex);
        }

        return addresses;
    }

    /// <summary>
    /// Messages newest first with their text and what is attached, nothing of it opened: senders are empty, contacts and
    /// sizes missing. Throws when the store gives no answer.
    /// </summary>
    /// <param name="where">An SQL condition; null for every message.</param>
    public static List<SmsMessage> Read(Context c, string? where, CancellationToken token, int? limit = null)
    {
        var rows = new List<Row>();
        using (var cursor = Query(c, Messages, WithSim(c, RowColumns),
            where is null ? Shown : $"({where}) AND {Shown}", limit is { } n ? $"{NewestFirst} LIMIT {n}" : NewestFirst))
        {
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                rows.Add(new Row(
                    cursor.GetLong(0),
                    cursor.GetLong(1),
                    // This store counts seconds, the SMS store milliseconds.
                    cursor.GetLong(2) * 1000,
                    cursor.GetInt(3),
                    cursor.GetInt(4) != 0,
                    cursor.GetInt(5),
                    MmsConversation.SubjectFromStore(cursor.GetString(6), cursor.GetInt(7)),
                    cursor.GetLong(8) * 1000,
                    cursor.GetLong(9),
                    cursor.GetString(10),
                    SimOf(cursor, RowColumns.Length)));
            }
        }

        var parts = ReadParts(c, rows, token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return rows.ConvertAll(row => ToMessage(row, parts.GetValueOrDefault(row.Id), now));
    }

    private static SmsMessage ToMessage(Row row, List<(string? Text, MmsAttachment? Attachment)>? parts, long now)
    {
        var outgoing = row.Box != BoxInbox;
        var announced = row.Type == TypeWaiting;
        return new SmsMessage(
            MmsRowId.FromStore(row.Id),
            row.ThreadId,
            string.Empty,
            MmsConversation.Body(row.Subject, (parts ?? []).Where(p => p.Attachment is null).Select(p => p.Text!)),
            DateTimeOffset.FromUnixTimeMilliseconds(row.DateMs).LocalDateTime,
            outgoing,
            // No delivery reports are asked for, so none can be claimed.
            IsDelivered: false,
            HasFailed: row.Box == BoxFailed,
            row.SubId,
            IsRead: row.Read || outgoing,
            IsSent: row.Box == BoxSent,
            IsUnconfirmed: row.Box == BoxOutbox && MmsOutbox.IsUnconfirmed(row.TransactionId, row.DateMs, now),
            Mms: new MmsContent(
                row.Subject,
                (parts ?? []).Where(p => p.Attachment is not null).Select(p => p.Attachment!).ToList(),
                announced ? MmsDownloads.StateOf(row.Id, row.ExpiresAtMs) : MmsDownloadState.Complete,
                Size: row.Size,
                // On other rows it is how long the carrier was to keep trying.
                ExpiresAtMs: announced ? row.ExpiresAtMs : 0));
    }

    private static Dictionary<long, List<(string? Text, MmsAttachment? Attachment)>> ReadParts(Context c, List<Row> rows, CancellationToken token)
    {
        var parts = new Dictionary<long, List<(string?, MmsAttachment?)>>();
        foreach (var chunk in rows.Select(r => r.Id).Chunk(IdsPerQuery))
        {
            using var cursor = Query(c, AllParts,
                // Whole, a text larger than a cursor's window (2 MB) would make every message read with it unreadable.
                ["_id", "mid", "ct", "name", "fn", "cl", $"substr(text, 1, {MmsConversation.MaxBodyChars + 1})"],
                $"mid IN ({string.Join(",", chunk)}) AND ct NOT LIKE 'application/smil%'",
                "seq, _id");
            while (cursor.MoveToNext())
            {
                token.ThrowIfCancellationRequested();
                var messageId = cursor.GetLong(1);
                if (!parts.TryGetValue(messageId, out var list))
                    parts[messageId] = list = [];

                var type = cursor.GetString(2)!;
                var text = cursor.GetString(6);
                // The store keeps only the exact type in the row. Any other spelling of it is in a file, to be opened like one.
                list.Add(type == "text/plain" || (text is not null && IsPlainText(type))
                    ? (text ?? string.Empty, null)
                    : (null, new MmsAttachment(cursor.GetLong(0), type, NameOf(cursor), 0)));
            }
        }

        return parts;
    }

    // Some apps leave the charset in the type.
    private static bool IsPlainText(string contentType) =>
        contentType.AsSpan(0, contentType.IndexOf(';') is >= 0 and var end ? end : contentType.Length).Trim()
            .Equals("text/plain", StringComparison.OrdinalIgnoreCase);

    // Apps differ in which of the three they fill: name, fn and cl, as columns 3 to 5 of the query. The names this app makes
    // up for the store's files say nothing.
    private static string? NameOf(ICursor part)
    {
        for (var column = 3; column <= 5; column++)
        {
            if (part.GetString(column) is { } name && !string.IsNullOrWhiteSpace(name) && !name.StartsWith(FilePrefix, StringComparison.Ordinal))
                return MmsConversation.SubjectFromStore(name, Utf8);
        }

        return null;
    }

    private static List<SmsMessage> Open(Context c, List<SmsMessage> messages, CancellationToken token)
    {
        if (messages.Count == 0)
            return messages;

        var addresses = Addresses(c, messages.Select(m => MmsRowId.ToStore(m.Id)));
        return messages.ConvertAll(message =>
        {
            token.ThrowIfCancellationRequested();
            var address = addresses.GetValueOrDefault(MmsRowId.ToStore(message.Id));
            return message with
            {
                Address = address ?? string.Empty,
                Mms = message.Mms! with
                {
                    Sender = message.IsOutgoing ? null : address,
                    Attachments = message.Mms.Attachments.Select(a => Open(c, a)).ToList()
                }
            };
        });
    }

    /// <summary>
    /// With what its row in the chat shows. A photo is left as it is: its row shows no size, and a chat full of them would
    /// open every file once more for nothing.
    /// </summary>
    private static MmsAttachment Open(Context c, MmsAttachment attachment)
    {
        if (attachment.Kind == MmsAttachmentKind.Photo)
            return attachment;

        try
        {
            var uri = ContentUris.WithAppendedId(AllParts, attachment.PartId);
            if (attachment.Kind != MmsAttachmentKind.Contact)
            {
                using var file = c.ContentResolver?.OpenFileDescriptor(uri, "r");
                return attachment with { Size = Math.Max(0, file?.StatSize ?? 0) };
            }

            using var stream = c.ContentResolver?.OpenInputStream(uri);
            if (stream is null)
                return attachment;

            var bytes = new byte[ContactCard.MaxVCardChars];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            // Written anew: the file may be in another charset, and hold a photo nobody looks at.
            return attachment with { Size = length, Text = ContactCard.FromVCard(bytes.AsSpan(0, length))?.ToVCard() };
        }
        catch (Exception ex)
        {
            Warn("Opening an attachment", ex);
            return attachment;
        }
    }

    /// <summary>The message's text, or words for what it holds when it has none.</summary>
    public static string PreviewOf(SmsMessage message) =>
        message.Body.Length > 0 ? message.Body : MmsText.Describe(message.Mms!);

    /// <summary>When the message was sent or received, in the milliseconds the stores and cursors count in.</summary>
    public static long DateMsOf(SmsMessage message) =>
        // Through UTC: a local time repeats when the clocks are set back.
        new DateTimeOffset(message.Timestamp.ToUniversalTime()).ToUnixTimeMilliseconds();

    /// <summary>How many messages were unread.</summary>
    public static int MarkRead(Context c, long threadId) =>
        HasAny(c) ? SetRead(c, true, $"thread_id = {threadId} AND read = 0") : 0;

    public static bool MarkUnread(Context c, long storeId) => SetRead(c, false, $"_id = {storeId}") > 0;

    private static int SetRead(Context c, bool read, string where)
    {
        try
        {
            using var values = new ContentValues();
            values.Put("read", read ? 1 : 0);
            values.Put("seen", read ? 1 : 0);
            return c.ContentResolver?.Update(Messages, values, where, null) ?? 0;
        }
        catch (Exception ex)
        {
            Warn("Marking messages", ex);
            return 0;
        }
    }

    /// <summary>The newest received message of a conversation; null when it has none.</summary>
    public static (long StoreId, long DateMs)? NewestReceived(Context c, long threadId)
    {
        if (!HasAny(c))
            return null;

        try
        {
            using var cursor = Query(c, Messages, ["_id", "date"],
                $"thread_id = {threadId} AND msg_box = {BoxInbox} AND {Shown}", $"{NewestFirst} LIMIT 1");
            return cursor.MoveToFirst() ? (cursor.GetLong(0), cursor.GetLong(1) * 1000) : null;
        }
        catch (Exception ex)
        {
            Warn("Finding the newest message", ex);
            return null;
        }
    }

    /// <summary>Deletes messages with their attachments. Returns how many there were; throws when the store refuses.</summary>
    public static int DeleteMany(Context c, IReadOnlyCollection<long> storeIds)
    {
        var deleted = storeIds.Count == 0 ? 0 : c.ContentResolver?.Delete(Messages, $"_id IN ({string.Join(",", storeIds)})", null) ?? 0;
        if (deleted > 0)
        {
            foreach (var id in storeIds)
                MmsDownloads.Forget(id);
        }

        return deleted;
    }

    /// <summary>Which of these messages are there. Throws when the store gives no answer.</summary>
    public static HashSet<long> Existing(Context c, IReadOnlyCollection<long> storeIds)
    {
        var ids = new HashSet<long>();
        using var cursor = Query(c, Messages, ["_id"], $"_id IN ({string.Join(",", storeIds)})", null);
        while (cursor.MoveToNext())
            ids.Add(cursor.GetLong(0));
        return ids;
    }

    /// <summary>
    /// Deletes what a conversation holds besides the messages it shows: reports, and drafts of another app, which SMS
    /// drafts are deleted like too. Left behind they keep the emptied conversation alive.
    /// </summary>
    public static void DeleteHidden(Context c, IEnumerable<long> threadIds)
    {
        if (!HasAny(c))
            return;

        try
        {
            // IS NOT 1, for the rows where a missing value makes the condition neither true nor false.
            c.ContentResolver?.Delete(Messages, $"thread_id IN ({string.Join(",", threadIds)}) AND ({Shown}) IS NOT 1", null);
        }
        catch (Exception ex)
        {
            Warn("Deleting drafts and reports", ex);
        }
    }

    private static ICursor Query(Context c, global::Android.Net.Uri uri, string[] columns, string where, string? order) =>
        c.ContentResolver?.Query(uri, columns, where, null, order) ?? throw new InvalidOperationException("The MMS store gave no answer.");
}
