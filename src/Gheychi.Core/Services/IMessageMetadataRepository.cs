using Gheychi.Core.Models;

namespace Gheychi.Core.Services;

public interface IMessageMetadataRepository
{
    Task<MessageMetadata?> GetAsync(long messageId);
    Task<IReadOnlyDictionary<long, MessageMetadata>> GetForMessagesAsync(IEnumerable<long> messageIds);
    Task<IReadOnlyList<MessageMetadata>> GetStarredForThreadAsync(long threadId);
    Task<IReadOnlyList<long>> GetAllStarredMessageIdsAsync();
    Task SetStarredAsync(long messageId, long threadId, bool isStarred);
    Task SetReactionAsync(long messageId, long threadId, string? emoji, bool fromMe);

    /// <summary>The message is stored under another id now: its star and reaction go with it.</summary>
    Task MoveAsync(long fromId, long toId);
    Task DeleteAsync(IEnumerable<long> messageIds);

    /// <param name="keepMms">For a conversation whose multimedia messages are not all gone: only what belongs to its SMS.</param>
    Task DeleteForThreadsAsync(IEnumerable<long> threadIds, bool keepMms = false);
}
