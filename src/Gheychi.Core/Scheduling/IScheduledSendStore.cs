using Gheychi.Core.Mms;

namespace Gheychi.Core.Scheduling;

public interface IScheduledSendStore
{
    IReadOnlyList<ScheduledMessage> GetAll();

    IReadOnlyList<ScheduledMessage> ForThread(long threadId);

    void Add(ScheduledMessage message);

    /// <summary>
    /// Takes the message out and returns it, or null when it is already gone. Whoever gets it sends it: the in-app timer
    /// and the alarm both ask, and only one of them is handed the message, so it never goes twice. Undo and delete use it too.
    /// A multimedia one goes to <see cref="Sending"/> at the same time, and stays there until <see cref="Finish"/>.
    /// </summary>
    ScheduledMessage? Claim(string id);

    /// <summary>The multimedia messages that are neither waiting any more nor all handed over yet. They own their attachments.</summary>
    IReadOnlyList<MmsSendJob> Sending();

    /// <summary>Those of <see cref="Sending"/> that were left when the app ended the last time; nobody works on them now.</summary>
    IReadOnlyList<MmsSendJob> Interrupted();

    /// <summary>
    /// Adds a message being sent, or replaces it. False when the disk did not take it, as a full one does: at the next start the
    /// message may be found as it was before, so nothing of it may be handed over.
    /// </summary>
    bool Save(MmsSendJob job);

    /// <summary>It is sent, or somebody else owns it again.</summary>
    void Finish(string id);

    /// <summary>Raised after any change, from whichever thread made it.</summary>
    event Action? Changed;
}
