using System.Text;
using Gheychi.Core.Services;

namespace Gheychi.Core.Backup;

/// <summary>Matches the messages of a backup with the ones on the phone.</summary>
public static class BackupMerge
{
    /// <summary>
    /// The backup's messages the phone does not have, so restoring twice adds nothing the second time. A message with no
    /// address is left out: the SMS store refuses it, and would refuse the rest of the restore with it.
    /// </summary>
    public static List<BackupMessage> Missing(IEnumerable<StoredSms> phone, IEnumerable<BackupMessage> backup)
    {
        var known = phone.Select(s => KeyOf(s.Message)).ToHashSet();
        return backup
            .Where(m => m.Type is >= SmsStatusHelper.TypeInbox and <= SmsStatusHelper.TypeQueued
                        && !string.IsNullOrWhiteSpace(m.Address)
                        && !known.Contains(KeyOf(m)))
            .ToList();
    }

    /// <summary>The backup's starred and reacted messages, each with its row on the phone.</summary>
    public static List<(StoredSms Row, BackupMessage Message)> Marks(IEnumerable<StoredSms> phone, IEnumerable<BackupMessage> backup)
    {
        var marked = new Dictionary<MessageKey, BackupMessage>();
        foreach (var message in backup.Where(m => m.Starred || m.Reaction is not null))
            marked.TryAdd(KeyOf(message), message);

        var found = new List<(StoredSms, BackupMessage)>();
        if (marked.Count == 0)
            return found;

        foreach (var row in phone)
        {
            if (marked.Remove(KeyOf(row.Message), out var message))
                found.Add((row, message));
        }

        return found;
    }

    /// <summary>The address each conversation is saved under: as the other side writes it, when they have written.</summary>
    // shortcut: a thread with several recipients is saved under one of them, until group chats are supported.
    public static Dictionary<long, string> ThreadAddresses(IEnumerable<StoredSms> phone) =>
        phone
            .Where(s => !string.IsNullOrWhiteSpace(s.Message.Address))
            .GroupBy(s => s.ThreadId)
            .ToDictionary(g => g.Key, g => ConversationAddress(g.Select(s => s.Message)));

    /// <summary>The address each conversation of a backup is put back under, by <see cref="PhoneNumberNormalizer.ToLookupKey"/>.</summary>
    public static Dictionary<string, string> ConversationAddresses(IEnumerable<BackupMessage> backup) =>
        backup.GroupBy(m => PhoneNumberNormalizer.ToLookupKey(m.Address)).ToDictionary(g => g.Key, ConversationAddress);

    private static string ConversationAddress(IEnumerable<BackupMessage> messages) =>
        (messages.FirstOrDefault(m => m.Type == SmsStatusHelper.TypeInbox) ?? messages.First()).Address;

    private readonly record struct MessageKey(string Address, long DateMs, int Type, string Body);

    // The type as it would be restored, and the text as it comes out of a file: half an emoji does not survive one.
    private static MessageKey KeyOf(BackupMessage message) => new(
        PhoneNumberNormalizer.ToLookupKey(message.Address),
        message.DateMs,
        TrashPolicy.RestoredType(message.Type),
        Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(message.Body)));
}
