using Android.Content;
using Android.Content.PM;
using Android.Provider;
using AndroidX.Core.Content;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.Core.Mms;
using Gheychi.Core.Services;

namespace Gheychi.App.Platforms.Android.Notifications;

internal readonly record struct UnreadMessage(string Body, long TimestampMillis, string Sender, bool IsMms = false);

/// <summary>The few provider reads a notification needs. Each is one small indexed query.</summary>
internal static class ConversationReader
{
    public const int MaxUnreadShown = 5;

    // Android refuses a notification of about a megabyte, and with it every later message of the conversation. An SMS never comes near.
    private const int MaxMmsChars = 1000;

    private static readonly string UnreadFilter =
        $"{Telephony.Sms.InterfaceConsts.ThreadId} = ? AND {Telephony.Sms.InterfaceConsts.Read} = 0 AND {Telephony.Sms.InterfaceConsts.Type} = {(int)SmsMessageType.Inbox}";

    public static long ReadThreadId(Context context, global::Android.Net.Uri messageRow)
    {
        try
        {
            using var cursor = context.ContentResolver?.Query(
                messageRow, [Telephony.Sms.InterfaceConsts.ThreadId], null, null, null);
            return cursor is not null && cursor.MoveToFirst() ? cursor.GetLong(0) : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static int CountUnread(Context context, long threadId) => CountUnreadSms(context, threadId) + MmsStore.CountUnread(context, threadId);

    private static int CountUnreadSms(Context context, long threadId)
    {
        var uri = Telephony.Sms.ContentUri;
        if (uri is null)
            return 0;

        try
        {
            using var cursor = context.ContentResolver?.Query(
                uri,
                [Telephony.Sms.InterfaceConsts.Id],
                UnreadFilter,
                [threadId.ToString()],
                null);
            return cursor?.Count ?? 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Newest unread incoming messages of the thread, oldest first.</summary>
    public static List<UnreadMessage> ReadUnread(Context context, long threadId)
    {
        var unread = ReadUnreadSms(context, threadId);
        var mms = MmsStore.ReadUnread(context, threadId, MaxUnreadShown);
        if (mms.Count == 0)
            return unread;

        // Oldest first like the SMS: the sort leaves messages of the same moment in the order they are added.
        mms.Reverse();
        var senders = MmsStore.Addresses(context, mms.Select(m => MmsRowId.ToStore(m.Id)));
        unread.AddRange(mms.Select(m => new UnreadMessage(
            MmsConversation.Cut(MmsStore.PreviewOf(m), MaxMmsChars), MmsStore.DateMsOf(m), senders.GetValueOrDefault(MmsRowId.ToStore(m.Id)) ?? string.Empty, IsMms: true)));
        return unread.OrderBy(m => m.TimestampMillis).TakeLast(MaxUnreadShown).ToList();
    }

    private static List<UnreadMessage> ReadUnreadSms(Context context, long threadId)
    {
        var result = new List<UnreadMessage>(MaxUnreadShown);
        var uri = Telephony.Sms.ContentUri;
        if (uri is null)
            return result;

        try
        {
            using var cursor = context.ContentResolver?.Query(
                uri,
                [Telephony.Sms.InterfaceConsts.Body, Telephony.Sms.InterfaceConsts.Date, Telephony.Sms.InterfaceConsts.Address],
                UnreadFilter,
                [threadId.ToString()],
                $"{Telephony.Sms.InterfaceConsts.Date} DESC LIMIT {MaxUnreadShown}");

            while (cursor is not null && cursor.MoveToNext())
                result.Add(new UnreadMessage(cursor.GetString(0) ?? string.Empty, cursor.GetLong(1), cursor.GetString(2) ?? string.Empty));
        }
        catch (Exception)
        {
            return result;
        }

        result.Reverse();
        return result;
    }

    /// <summary>
    /// Address-book name for the number, or null. Alphanumeric senders are never contacts, so they cost no query. For a group, its title
    /// when someone of it is a contact.
    /// </summary>
    public static string? ReadContactName(Context context, string address)
    {
        if (GroupConversation.IsGroup(address))
        {
            var names = GroupConversation.People(address).Distinct().ToDictionary(person => person, person => ReadContactName(context, person));
            return GroupConversation.KnownTitle(address, names.GetValueOrDefault);
        }

        if (address.Any(char.IsLetter) || !address.Any(char.IsDigit))
            return null;

        if (ContextCompat.CheckSelfPermission(context, global::Android.Manifest.Permission.ReadContacts) != Permission.Granted)
            return null;

        try
        {
            var filter = ContactsContract.PhoneLookup.ContentFilterUri;
            if (filter is null)
                return null;

            var uri = global::Android.Net.Uri.WithAppendedPath(filter, global::Android.Net.Uri.Encode(address));
            if (uri is null)
                return null;

            using var cursor = context.ContentResolver?.Query(
                uri, [ContactsContract.IContactsColumns.DisplayName], null, null, null);
            return cursor is not null && cursor.MoveToFirst() ? cursor.GetString(0) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
