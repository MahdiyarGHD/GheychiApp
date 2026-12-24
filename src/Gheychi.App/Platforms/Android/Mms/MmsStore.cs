using System.Text;
using Android.Content;
using Android.Database;
using Android.Provider;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.Core.Mms;
using AndroidUri = global::Android.Net.Uri;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>A message that waits at the carrier, as the store has it.</summary>
/// <param name="Id">The store's own.</param>
internal sealed record MmsWaiting(
    long Id, long ThreadId, string? Sender, string? Subject, string Location, string? TransactionId,
    long DateMs, long ExpiresAtMs, long Size, int SubId, bool Read);

/// <summary>What the outbox knows a sent message by.</summary>
/// <param name="TransactionId">See <see cref="MmsTransactionId"/>; null when another app sent it, or when it was restored.</param>
internal sealed record MmsOutgoing(long Id, long ThreadId, int Box, string? TransactionId, int SubId);

/// <summary>
/// Multimedia messages in the phone's own store (<c>content://mms</c>), where every messaging app finds them. The store has no
/// transactions: each step leaves something the next attempt can finish if the app ends right after it. The ids here are the
/// store's own; <see cref="MmsRowId"/> makes the app's of them. Nothing throws unless it says so, and all of it is off the main thread.
/// </summary>
internal static partial class MmsStore
{
    // Numbered like the SMS types.
    private const int BoxInbox = 1;
    internal const int BoxSent = 2;
    private const int BoxDraft = 3;
    internal const int BoxOutbox = 4;
    internal const int BoxFailed = 5;

    // The protocol's message types, as the store's m_type has them.
    private const int TypeSent = 128;
    private const int TypeWaiting = 130;
    private const int TypeRetrieved = 132;

    private const int AddressBcc = 129;
    private const int AddressCc = 130;
    private const int AddressFrom = 137;
    private const int AddressTo = 151;

    private const int Utf8 = 106;
    private const int NoSim = -1;

    /// <summary>
    /// What a waiting message is in the trash: its only part, which names where to get it. With a capital, which no type of a
    /// received part has (<see cref="MmsPart.ContentType"/>), so no message can pass for one.
    /// </summary>
    private const string WaitingPart = "Gheychi/waiting";

    /// <summary>Start of the names the app gives to the files in the store.</summary>
    private const string FilePrefix = "part_";

    // The arguments are those of MessageOf. Where the carrier leaves the id off the address, all its messages have the same.
    private const string SameMessage = "(ct_l = ? OR (ct_l = ? AND COALESCE(tr_id, '') = ?))";

    private static readonly AndroidUri Messages = AndroidUri.Parse("content://mms")!;

    // Looking for a message and storing it is one step: a repeated push and a late answer run beside the first ones.
    private static readonly object WriteLock = new();

    private static bool? _hasSimColumn;

    /// <summary>
    /// Stores an announced message, before anything else is done with it. 0 when it is stored already, waiting or downloaded,
    /// or when the store refused it. The address is what tells a repeat. After a message expired the carrier may use its for another.
    /// </summary>
    /// <param name="location">Where to download it, see <see cref="MmsConversation.Location"/>.</param>
    public static long InsertNotification(Context c, MmsNotification n, string location, int subId, long receivedMs)
    {
        lock (WriteLock)
        {
            if (Find(c, $"m_type IN ({TypeWaiting}, {TypeRetrieved}) AND {SameMessage} AND (exp IS NULL OR exp > {receivedMs / 1000})", MessageOf(n)) > 0)
                return 0;
            return InsertWaiting(c, new MmsWaiting(
                0, 0, n.From, n.Subject, location, n.TransactionId, receivedMs, n.ExpiresAtMs, n.Size, subId, Read: false));
        }
    }

    /// <summary>The waiting message in that row; null when there is none (any more).</summary>
    public static MmsWaiting? ReadWaiting(Context c, long storeId)
    {
        try
        {
            string[] columns = ["thread_id", "ct_l", "tr_id", "date", "exp", "m_size", "read", "sub", "sub_cs"];
            using var row = c.ContentResolver!.Query(RowUri(storeId), WithSim(c, columns), $"m_type = {TypeWaiting}", null, null);
            if (row is null || !row.MoveToFirst() || row.GetString(1) is not { Length: > 0 } location)
                return null;

            var sender = ReadAddresses(c, storeId).FirstOrDefault(a => a.Type == AddressFrom).Address;
            return new MmsWaiting(
                storeId, row.GetLong(0), sender, MmsConversation.SubjectFromStore(row.GetString(7), row.GetInt(8)), location, row.GetString(2),
                row.GetLong(3) * 1000, row.GetLong(4) * 1000, row.GetLong(5), SimOf(row, columns.Length, storeId), row.GetInt(6) != 0);
        }
        catch (Exception ex)
        {
            Warn("Reading a waiting message", ex);
            return null;
        }
    }

    /// <summary>The row that waits for this message; 0 for none.</summary>
    public static long FindWaiting(Context c, MmsNotification n) => Find(c, $"m_type = {TypeWaiting} AND {SameMessage}", MessageOf(n));

    /// <summary>Whether this message is downloaded and stored.</summary>
    public static bool IsRetrieved(Context c, MmsNotification n) => Find(c, $"m_type = {TypeRetrieved} AND {SameMessage}", MessageOf(n)) > 0;

    // Whether the id was added is up to settings of the carrier that may load late, so both forms of the address are looked for.
    private static string[] MessageOf(MmsNotification n) =>
        [MmsConversation.Location(n.ContentLocation, n.TransactionId, appendId: true), n.ContentLocation, n.TransactionId];

    /// <summary>
    /// The downloaded form of a message that still waits, if all of it is stored; 0 otherwise. A downloaded message gets its
    /// location last (<see cref="InsertMessage"/>), so one that has it is whole.
    /// </summary>
    public static long FindRetrieved(Context c, MmsWaiting waiting) =>
        Find(c, $"m_type = {TypeRetrieved} AND ct_l = ? AND COALESCE(tr_id, '') = ?", waiting.Location, waiting.TransactionId ?? string.Empty);

    /// <summary>The conversation a stored message is in; 0 when it is not there.</summary>
    public static long ThreadOf(Context c, long storeId) => ConversationReader.ReadThreadId(c, RowUri(storeId));

    /// <summary>
    /// Stores a downloaded message in place of its announcement: at the same time in the chat, read if that was read meanwhile.
    /// A message to several people goes to their conversation, which only now is known, and is unread there. 0 when it could not be stored, or
    /// when nothing waits for it any more (it was stored before, or deleted); the announcement then stays as it is.
    /// </summary>
    public static long InsertRetrieved(Context c, MmsRetrieved m, long notificationId, int subId)
    {
        lock (WriteLock)
        {
            if (ReadWaiting(c, notificationId) is not { } waiting)
                return 0;

            var id = FindRetrieved(c, waiting);
            if (id == 0)
            {
                RemoveUnfinished(c, waiting);
                var sender = m.From ?? waiting.Sender;
                var people = MmsConversation.Participants(sender, m.To, m.Cc, MmsSims.OwnNumbers(c, subId, m.To, m.Cc));
                MmsSims.LearnOwnNumber(c, subId, sender, m.To, m.Cc);

                var row = MessageRow(TypeRetrieved, BoxInbox, waiting.DateMs, m.Subject ?? waiting.Subject, m.Parts, waiting.Read);
                row.Put("tr_id", waiting.TransactionId);
                row.Put("m_id", m.MessageId);
                if (waiting.ExpiresAtMs > 0)
                    row.Put("exp", waiting.ExpiresAtMs / 1000);
                if (m.RetrieveStatus != 0)
                    row.Put("retr_st", m.RetrieveStatus);

                id = InsertMessage(c, row, people, subId, m.Parts,
                    [(AddressFrom, sender ?? MmsConversation.UnknownSender), .. AsAddresses(AddressTo, m.To), .. AsAddresses(AddressCc, m.Cc)],
                    ("ct_l", waiting.Location));
                if (id == 0)
                    return 0;
            }

            if (waiting.Read && ThreadOf(c, id) != waiting.ThreadId)
                MarkUnread(c, id);
            Delete(c, notificationId);
            return id;
        }
    }

    /// <summary>
    /// Stores a message to be sent, in the outbox. 0 when the store refused it; nothing may be sent then. It gets its transaction
    /// id last, so a row in the outbox without one was never finished.
    /// </summary>
    /// <param name="threadId">Its conversation; 0 for the one of <paramref name="to"/>.</param>
    public static long InsertOutgoing(Context c, IReadOnlyList<string> to, IReadOnlyList<MmsPart> parts, int subId, long threadId, string transactionId)
    {
        var row = MessageRow(TypeSent, BoxOutbox, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, parts, read: true);
        // All of them: another attempt reads from here who it goes to.
        return KeepSim(subId, InsertMessage(
            c, row, to, subId, parts, [(AddressFrom, MmsConversation.Self), .. to.Select(a => (AddressTo, a))], ("tr_id", transactionId), threadId));
    }

    // The row may have to do without its SIM (InsertRow), and another attempt must not go out by a different one.
    private static long KeepSim(int subId, long id)
    {
        // Before Android 9 the store gives a deleted row's id to the next one.
        MmsDownloads.Forget(id);
        if (id > 0 && subId >= 0)
            MmsDownloads.RememberSim(id, subId);
        return id;
    }

    /// <summary>Null when there is no such sent message (any more).</summary>
    public static MmsOutgoing? ReadOutgoing(Context c, long storeId) => ReadOutgoing(c, $"_id = {storeId}", []).FirstOrDefault();

    /// <summary>The messages whose transaction id begins like that, and all in the outbox for an empty one.</summary>
    /// <param name="prefix">Without the wildcards of SQL.</param>
    public static List<MmsOutgoing> FindOutgoing(Context c, string prefix) => prefix.Length == 0
        ? ReadOutgoing(c, $"msg_box = {BoxOutbox}", [])
        : ReadOutgoing(c, "tr_id LIKE ?", [prefix + "%"]);

    private static List<MmsOutgoing> ReadOutgoing(Context c, string where, string[] arguments)
    {
        var found = new List<MmsOutgoing>();
        try
        {
            string[] columns = ["_id", "thread_id", "msg_box", "tr_id"];
            using var row = c.ContentResolver!.Query(Messages, WithSim(c, columns), $"m_type = {TypeSent} AND {where}", arguments, "_id");
            while (row?.MoveToNext() == true)
                found.Add(new MmsOutgoing(row.GetLong(0), row.GetLong(1), row.GetInt(2), row.GetString(3), SimOf(row, columns.Length, row.GetLong(0))));
        }
        catch (Exception ex)
        {
            Warn("Reading sent messages", ex);
        }

        return found;
    }

    /// <summary>Puts a message back into the outbox for another attempt, as of now.</summary>
    public static bool Reopen(Context c, long storeId, string transactionId)
    {
        var values = new ContentValues();
        values.Put("tr_id", transactionId);
        values.Put("date", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        values.PutNull("resp_st");
        return SetBox(c, storeId, BoxOutbox, values);
    }

    /// <summary>
    /// Removes what is left of messages the app was ended in while it stored them. Another try has all of it, see <see cref="MmsOutbox"/>.
    /// </summary>
    public static void RemoveUnfinishedOutgoing(Context c)
    {
        lock (WriteLock)
        {
            try
            {
                c.ContentResolver!.Delete(Messages, $"m_type = {TypeSent} AND msg_box = {BoxOutbox} AND tr_id IS NULL AND creator = ?", [c.PackageName!]);
            }
            catch (Exception ex)
            {
                Warn("Removing unfinished messages", ex);
            }
        }
    }

    /// <summary>Puts a message back that <see cref="ReadArchived"/> gave. 0 when the store refused it.</summary>
    /// <param name="threadId">Its conversation; 0 for the one of its people.</param>
    public static long InsertArchived(Context c, ArchivedMms m, long threadId = 0)
    {
        if (m.Parts is [{ ContentType: WaitingPart, Name: { } location, Data.Length: 2 * sizeof(long) } announced])
        {
            lock (WriteLock)
            {
                // The carrier may have announced it again meanwhile.
                var there = Find(c, $"m_type IN ({TypeWaiting}, {TypeRetrieved}) AND ct_l IN (?, ?) AND COALESCE(tr_id, '') = ?",
                    location, MmsConversation.Location(location, announced.ContentId, appendId: true), announced.ContentId ?? string.Empty);
                // With its SIM also when that is not in the phone now: it is the only one the carrier gives the message to.
                return there > 0 ? there : InsertWaiting(c, new MmsWaiting(
                    0, threadId, m.Sender, m.Subject, location, announced.ContentId, m.DateMs,
                    BitConverter.ToInt64(announced.Data, 0), BitConverter.ToInt64(announced.Data, sizeof(long)), m.SubId, m.Read));
            }
        }

        // The SIM may be gone by now, and from Android 14 a row of one the phone does not know is hidden.
        var subId = ActiveOrNone(m.SubId);
        if (m.Box != BoxInbox)
        {
            // Nobody would send now what was still on its way out: as failed it offers to be sent again.
            var sent = MessageRow(TypeSent, m.Box == BoxOutbox ? BoxFailed : m.Box, m.DateMs, m.Subject, m.Parts, read: true);
            return KeepSim(m.SubId, InsertMessage(
                c, sent, m.Recipients, subId, m.Parts, [(AddressFrom, MmsConversation.Self), .. AsAddresses(AddressTo, m.Recipients)], null, threadId));
        }

        var sender = m.Sender ?? MmsConversation.UnknownSender;
        var received = MessageRow(TypeRetrieved, BoxInbox, m.DateMs, m.Subject, m.Parts, m.Read);
        return InsertMessage(c, received, [sender, .. m.Recipients], subId, m.Parts,
            [(AddressFrom, sender), (AddressTo, MmsConversation.Self), .. AsAddresses(AddressTo, m.Recipients)], null, threadId);
    }

    /// <summary>
    /// The whole message with the bytes of its parts, to keep outside the store. Null when some of it could not be read.
    /// Of a received message the recipients are the other people of its conversation, without the phone itself.
    /// </summary>
    public static ArchivedMms? ReadArchived(Context c, long storeId)
    {
        try
        {
            string[] columns = ["m_type", "msg_box", "date", "sub", "sub_cs", "read"];
            using var row = c.ContentResolver!.Query(RowUri(storeId), WithSim(c, columns), null, null, null);
            if (row is null || !row.MoveToFirst())
                return null;

            var box = row.GetInt(1);
            var subId = SimOf(row, columns.Length, storeId);
            var message = new ArchivedMms(
                [], null, MmsConversation.SubjectFromStore(row.GetString(3), row.GetInt(4)), row.GetLong(2) * 1000, box, subId, row.GetInt(5) != 0, []);

            if (row.GetInt(0) == TypeWaiting)
            {
                return ReadWaiting(c, storeId) is not { } waiting
                    ? null
                    : message with
                    {
                        Sender = waiting.Sender,
                        SubId = waiting.SubId,
                        Parts =
                        [
                            new MmsPart(WaitingPart, waiting.Location, waiting.TransactionId,
                                [.. BitConverter.GetBytes(waiting.ExpiresAtMs), .. BitConverter.GetBytes(waiting.Size)])
                        ]
                    };
            }

            var addresses = ReadAddresses(c, storeId);
            List<string> Of(int type) => addresses.Where(a => a.Type == type).Select(a => a.Address).ToList();
            var (to, cc) = (Of(AddressTo), Of(AddressCc));
            if (box != BoxInbox)
                return message with { Recipients = [.. to, .. cc, .. Of(AddressBcc)], Parts = ReadParts(c, storeId) };

            var sender = Of(AddressFrom).FirstOrDefault() ?? MmsConversation.UnknownSender;
            var people = MmsConversation.Participants(sender, to, cc, MmsSims.OwnNumbers(c, subId, to, cc));
            return message with { Sender = sender, Recipients = people.Where(p => p != sender).ToList(), Parts = ReadParts(c, storeId) };
        }
        catch (Exception ex)
        {
            Warn("Reading a whole message", ex);
            return null;
        }
    }

    /// <summary>Moves a message from here to another box.</summary>
    /// <param name="values">What else changes in its row.</param>
    public static bool SetBox(Context c, long storeId, int box, ContentValues? values = null)
    {
        try
        {
            values ??= new ContentValues();
            values.Put("msg_box", box);
            return c.ContentResolver!.Update(RowUri(storeId), values, null, null) > 0;
        }
        catch (Exception ex)
        {
            Warn("Moving a message to another box", ex);
            return false;
        }
    }

    /// <summary>Where the message is, for one that waits; for one that is downloaded, the mark that all of it is stored.</summary>
    public static bool SetLocation(Context c, long storeId, string location)
    {
        try
        {
            var values = new ContentValues();
            values.Put("ct_l", location);
            return c.ContentResolver!.Update(RowUri(storeId), values, null, null) > 0;
        }
        catch (Exception ex)
        {
            Warn("Changing a message's address", ex);
            return false;
        }
    }

    /// <summary>Deletes one message; the store takes its parts, their files and its addresses with it.</summary>
    public static bool Delete(Context c, long storeId)
    {
        try
        {
            return storeId > 0 && DeleteMany(c, [storeId]) > 0;
        }
        catch (Exception ex)
        {
            Warn("Deleting a message", ex);
            return false;
        }
    }

    private static long InsertWaiting(Context c, MmsWaiting waiting)
    {
        var sender = waiting.Sender ?? MmsConversation.UnknownSender;
        var row = MessageRow(TypeWaiting, BoxInbox, waiting.DateMs, waiting.Subject, [], waiting.Read);
        row.Put("ct_l", waiting.Location);
        row.Put("tr_id", waiting.TransactionId);
        row.Put("m_size", waiting.Size);
        if (waiting.ExpiresAtMs > 0)
            row.Put("exp", waiting.ExpiresAtMs / 1000);

        return KeepSim(waiting.SubId, InsertMessage(c, row, [sender], waiting.SubId, [], [(AddressFrom, sender)], null, waiting.ThreadId));
    }

    private static ContentValues MessageRow(int type, int box, long dateMs, string? subject, IReadOnlyList<MmsPart> parts, bool read)
    {
        var row = new ContentValues();
        row.Put("m_type", type);
        row.Put("msg_box", box);
        // Seconds, unlike the SMS store.
        row.Put("date", dateMs / 1000);
        row.Put("read", read ? 1 : 0);
        row.Put("seen", 1);
        // MMS 1.2.
        row.Put("v", 18);
        if (!string.IsNullOrWhiteSpace(subject))
        {
            row.Put("sub", MmsConversation.SubjectToStore(subject));
            row.Put("sub_cs", Utf8);
        }

        if (type != TypeWaiting)
        {
            row.Put("ct_t", "application/vnd.wap.multipart.related");
            row.Put("m_size", parts.Sum(p => (long)p.Data.Length));
            row.Put("text_only", parts.Count <= 2 && MmsConversation.ToStore(parts).All(p => p.IsText || p.IsSmil) ? 1 : 0);
        }

        return row;
    }

    private static IEnumerable<(int Type, string Address)> AsAddresses(int type, IEnumerable<string> addresses) =>
        addresses.Take(MmsConversation.MaxPeople).Select(a => (type, a));

    /// <summary>
    /// Stores a message in AOSP's order: the parts first, under a number no message has, so that no half of it is ever shown; then
    /// the row, the parts moved to it, and the addresses. What ends in an error is taken out again.
    /// shortcut: parts of an insert the app was killed in stay in the store, unseen; delete part rows with such a number if that ever adds up.
    /// </summary>
    /// <param name="mark">Written last: a message that has it is whole.</param>
    private static long InsertMessage(
        Context c, ContentValues row, IReadOnlyCollection<string> people, int subId, IReadOnlyList<MmsPart> parts,
        IEnumerable<(int Type, string Address)> addresses, (string Column, string Value)? mark = null, long threadId = 0)
    {
        lock (WriteLock)
        {
            var store = c.ContentResolver!;
            var placeholder = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long id = 0;
            try
            {
                foreach (var (i, part) in MmsConversation.ToStore(parts).Index())
                    InsertPart(store, placeholder, part, i);

                // Right before the row: the system may delete a conversation while it is empty.
                row.Put("thread_id", ThreadFor(c, people, threadId));
                if (HasSimColumn(c))
                    row.Put("sub_id", subId >= 0 ? subId : NoSim);
                id = InsertRow(c, row);
                if (id == 0)
                    throw new IOException();

                if (parts.Count > 0)
                {
                    var owner = new ContentValues();
                    owner.Put("mid", id);
                    if (store.Update(PartsUri(placeholder), owner, null, null) != parts.Count)
                        throw new IOException();
                }

                foreach (var (type, address) in addresses)
                {
                    var values = new ContentValues();
                    values.Put("address", MmsConversation.SubjectToStore(address));
                    values.Put("charset", Utf8);
                    values.Put("type", type);
                    if (IdOf(store.Insert(AddressesUri(id), values)) == 0)
                        throw new IOException();
                }

                // Parts and addresses tell nobody about themselves; a change of the row makes those who watch the store look again.
                var last = new ContentValues();
                last.Put("seen", 1);
                if (mark is { } done)
                    last.Put(done.Column, done.Value);
                if (store.Update(RowUri(id), last, null, null) == 0)
                    throw new IOException();
                return id;
            }
            catch (Exception ex)
            {
                Warn("Storing a message", ex);
                Delete(c, id);
                DeleteParts(store, placeholder);
                return 0;
            }
        }
    }

    // The conversation the message was written in, if it is still there. Looking it up by its people again can find another
    // one, whose numbers are written differently.
    private static long ThreadFor(Context c, IReadOnlyCollection<string> people, long threadId)
    {
        if (threadId > 0)
        {
            using var thread = c.ContentResolver!.Query(
                AndroidUri.Parse("content://mms-sms/conversations?simple=true")!, ["_id"], $"_id = {threadId}", null, null);
            if (thread?.Count > 0)
                return threadId;
        }

        // Android would open a second conversation for a group it had stored with the phone's own number, before that was known.
        if (people.Count > 1 && Services.AndroidSmsService.FindGroup(c, people) is > 0 and var group)
            return group;

        return Telephony.Threads.GetOrCreateThreadId(c, people.Distinct().ToList());
    }

    /// <summary>The new row's id once it can be read back; 0 when the store refused it.</summary>
    private static long InsertRow(Context c, ContentValues row)
    {
        var store = c.ContentResolver!;
        var id = IdOf(store.Insert(Messages, row));
        if (id > 0 && Exists(store, id))
            return id;

        // From Android 14 the row of a SIM the phone has no record of is refused, or taken and then hidden, also from this app.
        if (row.ContainsKey("sub_id"))
        {
            row.Put("sub_id", NoSim);
            if (id == 0)
            {
                id = IdOf(store.Insert(Messages, row));
            }
            else
            {
                var noSim = new ContentValues();
                noSim.Put("sub_id", NoSim);
                store.Update(RowUri(id), noSim, null, null);
            }

            if (id > 0 && Exists(store, id))
                return id;
        }

        Delete(c, id);
        return 0;
    }

    private static bool Exists(ContentResolver store, long id)
    {
        using var row = store.Query(RowUri(id), ["_id"], null, null, null);
        return row?.Count > 0;
    }

    private static void InsertPart(ContentResolver store, long messageId, MmsPart part, int index)
    {
        // Exactly these two have no file: the store keeps them in the row.
        var inRow = part.IsText || part.IsSmil;
        var values = new ContentValues();
        values.Put("ct", part.ContentType);
        // The layout comes first, as AOSP stores it; the others are read in the order they are written.
        values.Put("seq", part.IsSmil ? -1 : 0);
        // The store names the file after the time and this: without it two parts of one millisecond would share a file.
        values.Put("cl", inRow ? part.Name : FilePrefix + index);
        if (part.Name is not null)
        {
            values.Put("name", part.Name);
            values.Put("fn", part.Name);
        }

        if (part.ContentId is not null)
            values.Put("cid", $"<{part.ContentId}>");
        if (inRow)
        {
            values.Put("chset", Utf8);
            values.Put("text", Encoding.UTF8.GetString(part.Data));
        }

        var uri = store.Insert(PartsUri(messageId), values);
        if (IdOf(uri) == 0)
            throw new IOException();
        if (inRow)
            return;

        using var file = store.OpenOutputStream(uri!) ?? throw new IOException();
        file.Write(part.Data, 0, part.Data.Length);
    }

    private static List<MmsPart> ReadParts(Context c, long storeId)
    {
        var parts = new List<MmsPart>();
        using var rows = c.ContentResolver!.Query(PartsUri(storeId), ["_id", "cid", "ct", "name", "fn", "cl", "text"], null, null, "seq, _id")
                         ?? throw new IOException();
        while (rows.MoveToNext())
        {
            var type = rows.GetString(2) ?? "application/octet-stream";
            var data = rows.GetString(6) is { } text
                ? Encoding.UTF8.GetBytes(text)
                : type is "text/plain" or "application/smil" ? [] : ReadFile(c, rows.GetLong(0));
            parts.Add(new MmsPart(type, NameOf(rows), rows.GetString(1)?.Trim('<', '>'), data, type == "text/plain" ? "utf-8" : null));
        }

        return parts;
    }

    private static byte[] ReadFile(Context c, long partId)
    {
        try
        {
            using var file = c.ContentResolver!.OpenInputStream(AndroidUri.Parse($"content://mms/part/{partId}")!);
            using var bytes = new MemoryStream();
            file?.CopyTo(bytes);
            return bytes.ToArray();
        }
        catch (Java.IO.FileNotFoundException)
        {
            // The store lost it. Nothing is left to keep, and that must not make the message impossible to delete.
            return [];
        }
    }

    private static List<(int Type, string Address)> ReadAddresses(Context c, long storeId)
    {
        var addresses = new List<(int, string)>();
        using var rows = c.ContentResolver!.Query(AddressesUri(storeId), ["type", "address", "charset"], null, null, "_id");
        while (rows?.MoveToNext() == true)
        {
            if (MmsConversation.SubjectFromStore(rows.GetString(1), rows.GetInt(2)) is { } address)
                addresses.Add((rows.GetInt(0), address));
        }

        return addresses;
    }

    /// <summary>Removes announcements whose message is stored: the app ended right between the last two steps of <see cref="InsertRetrieved"/>.</summary>
    public static void RemoveReplaced(Context c)
    {
        try
        {
            c.ContentResolver!.Delete(
                Messages,
                $"m_type = {TypeWaiting} AND EXISTS (SELECT 1 FROM pdu done WHERE done.m_type = {TypeRetrieved} AND done.ct_l = pdu.ct_l AND done.tr_id = pdu.tr_id)",
                null);
        }
        catch (Exception ex)
        {
            Warn("Removing announcements", ex);
        }
    }

    // The app ended while it stored this message before. Only rows this app wrote, and never a whole one: that has its location.
    private static void RemoveUnfinished(Context c, MmsWaiting waiting)
    {
        if (waiting.TransactionId is not { } transactionId)
            return;

        try
        {
            c.ContentResolver!.Delete(
                Messages, $"m_type = {TypeRetrieved} AND ct_l IS NULL AND tr_id = ? AND creator = ?", [transactionId, c.PackageName!]);
        }
        catch (Exception ex)
        {
            Warn("Removing an unfinished message", ex);
        }
    }

    private static void DeleteParts(ContentResolver store, long messageId)
    {
        try
        {
            store.Delete(PartsUri(messageId), null, null);
        }
        catch (Exception ex)
        {
            Warn("Removing unfinished parts", ex);
        }
    }

    private static long Find(Context c, string selection, params string[] arguments)
    {
        try
        {
            using var row = c.ContentResolver!.Query(Messages, ["_id"], selection, arguments, "_id DESC LIMIT 1");
            return row is not null && row.MoveToFirst() ? row.GetLong(0) : 0;
        }
        catch (Exception ex)
        {
            Warn("Looking for a message", ex);
            return 0;
        }
    }

    /// <summary>Some phones name this column differently, and a query or an insert with a column that is not there fails as a whole.</summary>
    private static bool HasSimColumn(Context c)
    {
        if (_hasSimColumn is { } known)
            return known;

        using var withSim = c.ContentResolver!.Query(Messages, ["sub_id"], null, null, "_id LIMIT 1");
        if (withSim is not null)
            return (_hasSimColumn = true).Value;

        // Not an answer when the store cannot be read at all.
        using var any = c.ContentResolver.Query(Messages, ["_id"], null, null, "_id LIMIT 1");
        if (any is not null)
            _hasSimColumn = false;
        return any is null;
    }

    private static string[] WithSim(Context c, string[] columns) => HasSimColumn(c) ? [.. columns, "sub_id"] : columns;

    private static int SimOf(ICursor row, int column) => row.ColumnCount > column && !row.IsNull(column) ? row.GetInt(column) : NoSim;

    private static int SimOf(ICursor row, int column, long storeId) => SimOf(row, column) is >= 0 and var sim ? sim : MmsDownloads.SimOf(storeId);

    private static int ActiveOrNone(int subId)
    {
        try
        {
            return MmsSims.IsActive(subId) ? subId : NoSim;
        }
        catch (Exception)
        {
            return NoSim;
        }
    }

    // 0 also for what an app that is not the default one gets: an address that ends in 0.
    internal static long IdOf(AndroidUri? uri) => long.TryParse(uri?.LastPathSegment, out var id) && id > 0 ? id : 0;

    private static AndroidUri RowUri(long storeId) => ContentUris.WithAppendedId(Messages, storeId)!;

    private static AndroidUri PartsUri(long storeId) => AndroidUri.Parse($"content://mms/{storeId}/part")!;

    private static AndroidUri AddressesUri(long storeId) => AndroidUri.Parse($"content://mms/{storeId}/addr")!;

    // Only the kind of error: its text can hold numbers and addresses.
    private static void Warn(string what, Exception ex) =>
        global::Android.Util.Log.Warn(MmsTransport.LogTag, $"{what} failed: {ex.GetType().Name}");
}
