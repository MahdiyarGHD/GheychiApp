using Gheychi.Core.Backup;
using Gheychi.Core.Models;
using Gheychi.Core.Spam;

namespace Gheychi.Core.Services;

public interface ISmsService
{
    Task<bool> EnsureDefaultSmsAppAsync();
    bool IsDefaultSmsApp();
    Task<bool> EnsurePermissionsAsync();
    Task<IReadOnlyList<SmsThread>> GetThreadsAsync(CancellationToken cancellationToken = default);
    /// <summary>With a <paramref name="limit"/>: the newest messages older than <paramref name="olderThan"/> (the newest of all
    /// without one). Without: the whole conversation, oldest first.</summary>
    Task<IReadOnlyList<SmsMessage>> GetMessagesAsync(long threadId, int? limit = null, SmsPageCursor? olderThan = null, CancellationToken cancellationToken = default);
    /// <summary>
    /// Stores the message as outgoing before it is sent. Returns its row id, or 0 if it could not be stored. With a
    /// <paramref name="threadId"/> the row is filed in that conversation instead of the one the provider derives from the address.
    /// </summary>
    Task<long> QueueOutgoingAsync(string address, string text, int subId, long threadId = 0, CancellationToken cancellationToken = default);
    /// <summary>Sends the message. With a <paramref name="messageId"/> from <see cref="QueueOutgoingAsync"/> (or a failed message being retried) that row is updated in place; with 0 a row is created.</summary>
    Task<SmsSendResult> SendSmsAsync(string address, string text, int subId, long messageId = 0, CancellationToken cancellationToken = default);
    /// <summary>Puts a received message (e.g. one restored from spam) into the inbox. Returns its thread id, or 0 on failure.</summary>
    Task<long> RestoreIncomingAsync(string address, string body, DateTime timestamp, int subId, bool read = true);
    /// <summary>
    /// Puts quarantined messages into the inbox in one pass, without the per-message refresh
    /// <see cref="RestoreIncomingAsync"/> raises; the caller refreshes once. Returns the ids of the ones stored.
    /// </summary>
    Task<IReadOnlyList<long>> RestoreIncomingManyAsync(IReadOnlyList<SpamMessage> messages);
    /// <summary>Every received message, newest first, leaving out the ones the user locked.</summary>
    Task<IReadOnlyList<ReceivedSms>> GetReceivedMessagesAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Deletes received messages for good, without a trash copy, each only while its row is still exactly as given
    /// (read state included) and not locked. Returns the ids of the rows it deleted.
    /// </summary>
    Task<IReadOnlyList<long>> RemoveReceivedAsync(IReadOnlyList<ReceivedSms> messages, CancellationToken cancellationToken = default);
    /// <summary>Why a failed outgoing message failed, as recorded when it did; null when nothing is known.</summary>
    string? GetFailureReason(long messageId);
    Task<bool> MarkThreadAsReadAsync(long threadId, CancellationToken cancellationToken = default);
    Task<bool> MarkThreadAsUnreadAsync(long threadId, CancellationToken cancellationToken = default);
    Task<bool> DeleteThreadsAsync(IReadOnlyList<long> threadIds, CancellationToken cancellationToken = default);
    /// <summary>Puts messages from the trash back into the SMS store as they were. Returns how many came back.</summary>
    Task<int> RestoreMessagesAsync(IReadOnlyList<TrashedMessage> messages);
    /// <summary>Every message in the SMS store, newest first. Throws when the store cannot be read, so a backup is never silently empty.</summary>
    Task<IReadOnlyList<StoredSms>> GetAllMessagesAsync();
    /// <summary>
    /// Adds a backup's messages to the SMS store. <paramref name="progress"/> gets the count so far, from a background
    /// thread. Returns how many went in: fewer than given when the store refused some.
    /// </summary>
    Task<int> RestoreBackupAsync(IReadOnlyList<BackupMessage> messages, Action<int> progress);
    /// <summary>The conversation of each address, created when there is none, by <see cref="PhoneNumberNormalizer.ToLookupKey"/>.</summary>
    Task<IReadOnlyDictionary<string, long>> FindThreadsAsync(IEnumerable<string> addresses);
    Task<bool> DeleteMessagesAsync(IReadOnlyList<long> messageIds, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SimCardInfo>> GetActiveSimsAsync();
    Task<IReadOnlyDictionary<int, int>> GetSimSlotMapAsync();
    Task<IReadOnlyDictionary<int, string>> GetSimCarrierMapAsync();
    Task<bool> IsDualSimAsync();
    /// <summary>Every phone number in the address book, sorted by name. Empty without contacts permission.</summary>
    Task<IReadOnlyList<ContactEntry>> GetContactsAsync(CancellationToken cancellationToken = default);

    /// <summary>The saved contacts the user writes to most (Search's frequent row), at most <see cref="FrequentContacts.MaxCount"/>.</summary>
    Task<IReadOnlyList<FrequentContact>> GetFrequentContactsAsync(IReadOnlyDictionary<string, long> removedAt, CancellationToken cancellationToken = default);
    /// <summary>The address-book name of a number picked out of a message, matched the way the inbox names its senders; null when it is no contact's (see <see cref="PhoneNumberNormalizer.ToContactKey"/>).</summary>
    Task<string?> FindContactNameAsync(string number);
    /// <summary>Id of the conversation with <paramref name="address"/>, created when there is none yet; 0 on failure.</summary>
    Task<long> GetOrCreateThreadIdAsync(string address);
    Task<IReadOnlyList<SearchResultChat>> SearchChatsAsync(SearchQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SearchResultLink>> SearchLinksAsync(SearchQuery query, CancellationToken cancellationToken = default);
    /// <summary>The text of every message in the conversation, newest first: the input of in-chat search and the links list.</summary>
    Task<IReadOnlyList<ThreadTextRow>> GetThreadTextRowsAsync(long threadId, CancellationToken cancellationToken = default);
}
