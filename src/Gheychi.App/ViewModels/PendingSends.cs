using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.Core.Mms;
using Gheychi.Core.Scheduling;
using Gheychi.Core.Services;

namespace Gheychi.App.ViewModels;

/// <summary>
/// The messages of one conversation that are waiting to go out: the ones held by the send delay, which can still be
/// undone, and the ones scheduled for later. The chat shows a bar for each kind.
/// </summary>
public sealed class PendingSends : INotifyPropertyChanged
{
    private const int PreviewLength = 60;

    private readonly IScheduledSendStore? _store;
    private readonly IScheduledSendScheduler? _scheduler;
    private readonly IDateFormattingService _dates;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _threadId;
    private bool _attached;
    private bool _hasDelayed;
    private bool _hasScheduled;
    private string _delayText = string.Empty;
    private string _delayPreview = string.Empty;
    private string _delayFull = string.Empty;
    private bool _delayExpanded;
    private (string Id, string Preview)? _attachedPreview;
    private string _scheduledText = string.Empty;

    public PendingSends(IDateFormattingService dates)
    {
        _dates = dates;
        var services = IPlatformApplication.Current?.Services;
        _store = services?.GetService<IScheduledSendStore>();
        _scheduler = services?.GetService<IScheduledSendScheduler>();
        _tick.Tick += (_, _) => Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Sends a text this class has claimed: the chat appends it and hands it to the radio. A multimedia message does not come here:
    /// <see cref="MmsOutbox"/> sends it, and the chat finds it in the store.
    /// </summary>
    public Action<ScheduledMessage>? Send { get; set; }

    public bool HasDelayed => _hasDelayed;

    public string DelayText => _delayText;

    public string DelayPreview => _delayPreview;

    /// <summary>The whole text of the newest held message, for the bar when it is opened up to proofread it.</summary>
    public string DelayFull => _delayFull;

    /// <summary>The bar shows <see cref="DelayFull"/> instead of the one-line preview.</summary>
    public bool DelayExpanded => _delayExpanded;

    public void ToggleDelayExpanded() => Set(ref _delayExpanded, !_delayExpanded, nameof(DelayExpanded));

    public bool HasScheduled => _hasScheduled;

    public string ScheduledText => _scheduledText;

    public bool CanFireExactly => _scheduler?.CanFireExactly ?? true;

    /// <summary>The conversation the bars show; called again when the chat switches to another.</summary>
    public void Bind(long threadId)
    {
        _threadId = threadId;
        Refresh();
    }

    /// <summary>Starts following the store while the chat is on screen.</summary>
    public void Attach()
    {
        if (_attached || _store is null)
            return;

        _attached = true;
        _store.Changed += OnStoreChanged;
        Refresh();
    }

    public void Detach()
    {
        if (!_attached || _store is null)
            return;

        _attached = false;
        _store.Changed -= OnStoreChanged;
        _tick.Stop();
    }

    /// <summary>Raised after the waiting messages were read again; the chat drops the bubbles of messages that were sent without it.</summary>
    public event Action? Updated;

    /// <summary>The messages of the bound conversation held by the send delay, oldest first.</summary>
    public IReadOnlyList<ScheduledMessage> Held() =>
        _store?.ForThread(_threadId).Where(m => m.IsDelay).OrderBy(m => m.SendAtMillis).ToList() ?? [];

    /// <summary>
    /// Holds a typed message for the send delay and returns its id. Returns null when there is nowhere to keep it,
    /// and the caller sends it at once.
    /// </summary>
    /// <param name="address">For a group, see <see cref="ScheduledMessage.AddressOf"/>.</param>
    /// <param name="attachments">The folder, which belongs to the message from here on.</param>
    public string? Hold(long threadId, string address, string text, int subId, int delaySeconds, string? attachments = null)
    {
        if (_store is null || _scheduler is null || delaySeconds <= 0)
            return null;

        var message = new ScheduledMessage(NewId(), threadId, address, text, subId,
            DateTimeOffset.UtcNow.AddSeconds(delaySeconds).ToUnixTimeMilliseconds(), IsDelay: true, attachments);
        _store.Add(message);
        MmsOutbox.ReleaseDraft(attachments);
        _scheduler.Schedule(message);
        _ = SendAfterAsync(message.Id, delaySeconds);
        return message.Id;
    }

    /// <summary>
    /// The held messages, taken back so the user can edit them; they are not sent. Once their content is saved as a draft,
    /// <see cref="Release"/> is to be called.
    /// </summary>
    public IReadOnlyList<ScheduledMessage> Undo()
    {
        if (_store is null)
            return [];

        var taken = new List<ScheduledMessage>();
        foreach (var held in _store.ForThread(_threadId).Where(m => m.IsDelay))
        {
            if (_store.Claim(held.Id) is { } claimed)
            {
                _scheduler?.Cancel(claimed.Id);
                if (claimed.IsMultimedia)
                    _store.Save(new MmsSendJob(claimed, IsTakenBack: true));
                taken.Add(claimed);
            }
        }

        return taken;
    }

    /// <summary>
    /// The draft has what <see cref="Undo"/> gave. Until then the messages own their attachments, and are shown as not sent should
    /// the app end.
    /// </summary>
    /// <param name="draftAttachments">The draft's own folder, which stays.</param>
    public void Release(IReadOnlyList<ScheduledMessage> taken, string? draftAttachments)
    {
        foreach (var message in taken.Where(m => m.IsMultimedia))
        {
            _store?.Finish(message.Id);
            if (message.Attachments != draftAttachments)
                DeleteAttachments(message);
        }
    }

    /// <summary>Sends every held message now, oldest first, the way the timer would have; whoever claims a message first sends it, so none goes twice.</summary>
    public void SendHeldNow()
    {
        foreach (var held in Held())
            Dispatch(held.Id);
    }

    /// <param name="address">For a group, see <see cref="ScheduledMessage.AddressOf"/>.</param>
    /// <param name="attachments">The folder, which belongs to the message from here on.</param>
    public bool Schedule(long threadId, string address, string text, int subId, long atMillis, string? attachments = null)
    {
        if (_store is null || _scheduler is null)
            return false;

        var message = new ScheduledMessage(NewId(), threadId, address, text, subId, atMillis, IsDelay: false, attachments);
        _store.Add(message);
        MmsOutbox.ReleaseDraft(attachments);
        _scheduler.Schedule(message);
        return true;
    }

    public IReadOnlyList<ScheduledMessage> Scheduled() =>
        _store?.ForThread(_threadId).Where(m => !m.IsDelay).ToList() ?? [];

    public void SendNow(string id) => Dispatch(id);

    public void Delete(string id)
    {
        if (_store?.Claim(id) is not { } taken)
            return;

        _scheduler?.Cancel(taken.Id);
        _store.Finish(taken.Id);
        DeleteAttachments(taken);
    }

    // Should it fail, a later start deletes them: nobody names them any more.
    private static void DeleteAttachments(ScheduledMessage message)
    {
        if (message.Attachments is { } id)
            _ = Task.Run(() => AttachmentFolder.Open(MmsOutbox.Attachments, id)?.Delete());
    }

    /// <summary>Moves a scheduled message to another time.</summary>
    public void Reschedule(string id, long atMillis)
    {
        if (_store?.Claim(id) is not { } old || _scheduler is null)
            return;

        _scheduler.Cancel(old.Id);
        var moved = old with { Id = NewId(), SendAtMillis = atMillis };
        _store.Add(moved);
        _store.Finish(old.Id);
        _scheduler.Schedule(moved);
    }

    /// <summary>"Mon · Oct 5, 18:00": the day as the inbox words it, then the time.</summary>
    public string Describe(long atMillis)
    {
        var culture = CultureInfo.CurrentUICulture;
        var at = DateTimeOffset.FromUnixTimeMilliseconds(atMillis).LocalDateTime;
        return $"{_dates.FormatDayHeader(at, DateTime.Now, culture)}, {_dates.FormatMessageTime(at, culture)}";
    }

    private async Task SendAfterAsync(string id, int delaySeconds)
    {
        await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
        MainThread.BeginInvokeOnMainThread(() => Dispatch(id));
    }

    // Whoever claims the message sends it: this timer, or the alarm behind it when the app was not running.
    private void Dispatch(string id)
    {
        if (_store?.Claim(id) is not { } message)
            return;

        _scheduler?.Cancel(message.Id);
        if (message.IsMultimedia)
            _ = MmsOutbox.SendWaitingAsync(Platform.AppContext, message);
        else
            Send?.Invoke(message);
    }

    private void OnStoreChanged() => MainThread.BeginInvokeOnMainThread(Refresh);

    private void Refresh()
    {
        // Bind can come from a background thread, and the properties are bound to the UI.
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Refresh);
            return;
        }

        var pending = _store?.ForThread(_threadId) ?? [];
        var delayed = pending.Where(m => m.IsDelay).ToList();
        var scheduled = pending.Where(m => !m.IsDelay).ToList();
        var loc = LocalizationManager.Instance;

        var hasDelayed = delayed.Count > 0;
        var delayText = string.Empty;
        var delayPreview = string.Empty;
        var delayFull = string.Empty;
        if (hasDelayed)
        {
            delayPreview = PreviewOf(delayed[^1]);
            delayFull = delayed[^1].Text.Trim() is { Length: > 0 } full ? full : delayPreview;
            var left = Math.Max(1, (int)Math.Ceiling((delayed.Max(m => m.SendAtMillis) - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0));
            delayText = string.Format(loc["Chat_SendingIn"], left);
        }

        var scheduledText = scheduled.Count == 0
            ? string.Empty
            : string.Format(loc["Chat_ScheduledBar"], scheduled.Count, Describe(scheduled[0].SendAtMillis));

        if (hasDelayed)
            _tick.Start();
        else
            _tick.Stop();

        Set(ref _hasDelayed, hasDelayed, nameof(HasDelayed));
        Set(ref _delayText, delayText, nameof(DelayText));
        Set(ref _delayPreview, delayPreview, nameof(DelayPreview));
        Set(ref _delayFull, delayFull, nameof(DelayFull));
        if (!hasDelayed)
            Set(ref _delayExpanded, false, nameof(DelayExpanded));
        Set(ref _hasScheduled, scheduled.Count > 0, nameof(HasScheduled));
        Set(ref _scheduledText, scheduledText, nameof(ScheduledText));
        Updated?.Invoke();
    }

    /// <summary>The start of the text; without one, how much is attached.</summary>
    public string PreviewOf(ScheduledMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.Text) || message.Attachments is not { } folder)
            return Preview(message.Text);

        // Asked for every second while the bar counts down.
        if (_attachedPreview is not { } known || known.Id != message.Id)
        {
            var count = AttachmentFolder.Open(MmsOutbox.Attachments, folder)?.Items.Count ?? 0;
            var loc = LocalizationManager.Instance;
            _attachedPreview = known = (message.Id, count == 1 ? loc["Attach_ItemOne"] : string.Format(loc["Attach_Items"], LocalizedNumbers.Number(count)));
        }

        return known.Preview;
    }

    public static string Preview(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= PreviewLength ? flat : flat[..PreviewLength] + "…";
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
