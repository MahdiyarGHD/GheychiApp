using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Services;
using Gheychi.App.Ui;
using Gheychi.Core.Mms;
using Gheychi.Core.Models;
using Gheychi.Core.Scheduling;
using Gheychi.Core.Services;
using AndroidUri = global::Android.Net.Uri;

namespace Gheychi.App.ViewModels;

// What is attached to the message box, and sending it. A text alone to one person never comes through here.
public sealed partial class ChatViewModel
{
    // By conversation, while something is copied or sent. They are ahead of the draft until then, so a chat that was closed and
    // opened again meanwhile goes on with them.
    private static readonly Dictionary<long, ChatAttachments> AtWork = [];

    private ChatAttachments _attachments = new();

    /// <summary>
    /// Of the conversation that is open. Another one gets an object of its own: what is still being copied or sent in the old one
    /// ends there, and in its draft.
    /// </summary>
    internal ChatAttachments Attachments
    {
        get => _attachments;
        private set
        {
            _attachments.PropertyChanged -= OnAttachmentsChanged;
            _attachments = value;
            _attachments.PropertyChanged += OnAttachmentsChanged;
            OnPropertyChanged(nameof(Attachments));
            OnAttachmentsChanged(null, null);
        }
    }

    /// <summary>Anything about <see cref="Attachments"/> changed; also raised for every key that is pressed.</summary>
    public event Action? AttachmentsChanged;

    /// <summary>What is in the box does not go as one SMS, or something is still on its way into it.</summary>
    public bool HasMoreThanText => Attachments.IsBusy || Attachments.HasItems || Recipients.Count > 1;

    /// <summary>Everyone a message from the box goes to.</summary>
    private IReadOnlyList<string> Recipients => Thread.IsGroup ? GroupConversation.People(Thread.GroupAddress) : [SendAddress];

    private bool HasContent => Attachments.HasItems || !string.IsNullOrWhiteSpace(Draft);

    private void OnAttachmentsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs? e)
    {
        // Something was sent, or taken back.
        if (Attachments.Text is { } text)
            Draft = text;
        AttachmentsChanged?.Invoke();
    }

    private async Task<T> WorkAsync<T>(Func<ChatAttachments, Task<T>> work)
    {
        var (thread, attachments) = (Thread, Attachments);
        AtWork[thread.ThreadId] = attachments;
        try
        {
            return await work(attachments);
        }
        finally
        {
            if (!attachments.IsBusy)
                AtWork.Remove(thread.ThreadId);
            SaveDraft(thread, attachments);
        }
    }

    // ---- With the draft ---------------------------------------------------------------------------

    // While something is copied or sent only the text: whoever does that saves all of it when it is done.
    private void SaveDraft(ThreadItem thread, ChatAttachments attachments)
    {
        if (_drafts is null || thread.ThreadId <= 0)
            return;

        var draft = NewDraft(thread, attachments.Text ?? string.Empty, attachments.FolderId, attachments.SendAtMillis);
        if (attachments.IsBusy)
            _drafts.SaveText(draft, onlyIfKept: attachments.IsSending);
        else
            _drafts.Save(draft);
    }

    private static MessageDraft NewDraft(ThreadItem thread, string text, string? folderId, long? sendAtMillis) => new(
        thread.ThreadId, thread.IsGroup ? thread.GroupAddress : PhoneNumberNormalizer.ToSendAddress(thread.Phone), thread.Name, thread.SubId, text,
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), folderId, sendAtMillis);

    private Task LoadAttachmentsAsync(string folderId) => WorkAsync(attachments => attachments.LoadAsync(folderId));

    // What fits, and whether it goes at all, is up to the SIM.
    private void TargetAttachments()
    {
        if (_live)
            _ = Attachments.SetTargetAsync(ResolveSubId(0), Recipients.Count);
    }

    // ---- Adding and removing ----------------------------------------------------------------------

    internal async Task PickAsync(AttachmentSource source)
    {
        if (Attachments.Room == 0)
        {
            Toast.Show(string.Format(LocalizationManager.Instance["Attach_TooMany"], LocalizedNumbers.Number(MmsFit.MaxItems)));
            return;
        }

        var threadId = Thread.ThreadId;
        if (await AttachmentPicker.PickAsync(source, threadId, Attachments.Room) is { } picked && Thread.ThreadId == threadId)
            await AttachAsync(attachments => attachments.AddAsync(picked));
    }

    /// <summary>What another app shared to this conversation.</summary>
    public Task AttachAsync(IReadOnlyList<AndroidUri> files) => AttachAsync(attachments => attachments.AddAsync(files));

    private async Task AttachAsync(Func<ChatAttachments, Task<string?>> add)
    {
        if (await WorkAsync(add) is { } notice)
            Toast.Show(notice);
    }

    internal Task RemoveAttachmentAsync(AttachmentTile tile) => WorkAsync(attachments => attachments.RemoveAsync(tile));

    // ---- Sending ------------------------------------------------------------------------------------

    /// <summary>The time the message in the box goes out at; null to send it at once.</summary>
    internal void SetSendTime(long? atMillis)
    {
        Attachments.SendAtMillis = atMillis;
        FlushDraft();
    }

    /// <summary>Sends what is in the box when it is <see cref="HasMoreThanText"/>. False when it is still there, and then the user was told why.</summary>
    public async Task<bool> SendAttachedAsync()
    {
        if (!CanSend())
            return false;

        var (threadId, to, subId) = (Thread.ThreadId, Recipients, ResolveSubId(0));
        var text = Draft.Trim();
        FlushDraft();

        List<AttachmentItem> items = [.. Attachments.Tiles.Select(t => t.Item)];
        if (Pending.Hold(threadId, ScheduledMessage.AddressOf(to), text, subId, AppPreferences.SendDelaySeconds, Attachments.FolderId) is { } heldId)
        {
            _held[heldId] = AddHeldBubble(text, subId, DateTime.Now, items);
            EmptyBox();
            return true;
        }

        var outcome = await WorkAsync(async attachments =>
        {
            var outcome = await attachments.SendAsync(to, text, subId, threadId);
            // What was typed while it was made ready stays.
            if (outcome is { IsAccepted: true } && attachments.Text?.TrimStart() is { } typed && typed.StartsWith(text, StringComparison.Ordinal))
                attachments.Text = typed[text.Length..].TrimStart();
            return outcome;
        });
        if (outcome?.Notice is { } notice)
            Toast.Show(notice);
        return outcome is { IsAccepted: true };
    }

    /// <summary>Whether what is in the box can go; the user is told what is in the way.</summary>
    internal bool CanSend()
    {
        if (!CanReply || !HasContent || Attachments.IsBusy)
            return false;

        if (Attachments.Notice is not { } notice)
            return true;

        Toast.Show(notice);
        return false;
    }

    // A waiting message has all of it now.
    private void EmptyBox()
    {
        Attachments.Release();
        Draft = string.Empty;
        FlushDraft();
    }

    private async Task TakeBackAsync(IReadOnlyList<ScheduledMessage> taken)
    {
        var (mine, folderId) = await WorkAsync(async attachments =>
        {
            var mine = await attachments.TakeBackAsync(taken);
            attachments.Text = string.Join("\n", mine.Select(m => m.Text).Append(attachments.Text).Where(t => !string.IsNullOrEmpty(t)));
            return (mine, attachments.FolderId);
        });
        Pending.Release(mine, folderId);
    }

    private async Task RetryMmsAsync(ChatMessage message)
    {
        // The row that comes from the store when it is on its way replaces this one.
        var (hadFailed, wasUnconfirmed) = (message.HasFailed, message.IsUnconfirmed);
        message.HasFailed = false;
        message.IsUnconfirmed = false;
        if (await MmsOutbox.RetryAsync(Platform.AppContext, MmsRowId.ToStore(message.Id)))
            return;

        message.HasFailed = hadFailed;
        message.IsUnconfirmed = wasUnconfirmed;
        var isSimGone = message.SubId > 0 && ActiveSims.Count > 0 && ActiveSims.All(sim => sim.SubId != message.SubId);
        Toast.Show(LocalizationManager.Instance[isSimGone ? "Mms_ErrorSim" : "Chat_InfoFailed"]);
    }

    // ---- A held one in the list -----------------------------------------------------------------------

    // Let go by the delay, and not in the store yet: large photos take a while. The row takes their place.
    private readonly List<ChatMessage> _leaving = [];

    private void RemoveLeaving()
    {
        foreach (var bubble in _leaving)
        {
            Items.Remove(bubble);
            Messages.Remove(bubble);
        }

        _leaving.Clear();
        RemoveEmptyDaySeparators();
    }

    private static IReadOnlyList<AttachmentItem> ItemsOf(ScheduledMessage message) =>
        message.Attachments is { } folder ? AttachmentFolder.Open(MmsOutbox.Attachments, folder)?.Items ?? [] : [];

    private static List<MmsAttachment> ShownOf(IReadOnlyList<AttachmentItem> items) =>
        items.Select(i => new MmsAttachment(0, i.ContentType, i.Name, 0)).ToList();
}
