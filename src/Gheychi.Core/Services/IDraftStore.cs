using Gheychi.Core.Models;

namespace Gheychi.Core.Services;

public interface IDraftStore
{
    /// <summary>Counts every change, so a list built from the drafts can tell that it is out of date.</summary>
    int Version { get; }

    MessageDraft? Get(long threadId);

    IReadOnlyCollection<MessageDraft> GetAll();

    /// <summary>Keeps the draft of its conversation; a draft with neither text nor attachments nor a time is the same as none.</summary>
    void Save(MessageDraft draft);

    /// <summary>The same while its attachments are being worked on: they stay as they are saved.</summary>
    /// <param name="onlyIfKept">It is being sent: when it is gone, all of it went out, and it must not come back.</param>
    void SaveText(MessageDraft draft, bool onlyIfKept);

    void Remove(long threadId);

    void Remove(IEnumerable<long> threadIds);
}
