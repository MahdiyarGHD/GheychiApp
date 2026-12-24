using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Gheychi.App.Gestures;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Platforms.Android.Receivers;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.Core.Mms;
using Gheychi.Core.Models;
using Gheychi.Core.Notifications;
using Gheychi.Core.Scheduling;
using Gheychi.Core.Services;

namespace Gheychi.App.ViewModels;

public sealed record PreparedChatData(
    List<object> Items,
    List<ChatMessage> Messages,
    string StickyDate,
    int SimSlot,
    int? FirstUnreadIndex = null,
    int RawCount = 0,
    int SimSubId = 0,
    SmsPageCursor? Oldest = null
);

public sealed partial class ChatViewModel : INotifyPropertyChanged
{
    private const int RecentPageSize = 25;

    private static readonly Dictionary<long, PreparedChatData> RecentCache = [];
    private static readonly List<long> CacheOrder = [];
    private static readonly object CacheLock = new();
    private static CancellationTokenSource? _preloadCts;
    private static readonly object PreloadLock = new();
    private static IReadOnlyDictionary<int, int>? _simSlotMap;
    private static IReadOnlyDictionary<int, string>? _simCarrierMap;
    private static IReadOnlyList<SimCardInfo>? _activeSims;
    private static bool? _isDualSim;
    private static Task? _simLoadTask;
    private static readonly object SimInitLock = new();

    public IReadOnlyList<SimCardInfo> ActiveSims => _activeSims ?? Array.Empty<SimCardInfo>();

    private readonly ISmsService _smsService;
    private readonly SemaphoreSlim _queueGate = new(1, 1);
    private readonly IDateFormattingService _dateFormatter;
    private readonly IMessageMetadataRepository _metadataRepo;
    private readonly IThreadSettings? _threadSettings;
    private readonly IDraftStore? _drafts;
    private string _draft = string.Empty;
    private int _simSlot = 1;
    private string _stickyDate = string.Empty;
    private ThreadItem _thread;
    private int _loadedCount;
    private bool _hasMore = true;
    private bool _loadingOlder;

    public ChatViewModel(ThreadItem? thread = null, ISmsService? smsService = null, IDateFormattingService? dateFormatter = null, IMessageMetadataRepository? metadataRepo = null)
    {
        _smsService = smsService ?? IPlatformApplication.Current?.Services.GetService<ISmsService>() ?? throw new InvalidOperationException("ISmsService not resolved");
        _dateFormatter = dateFormatter ?? IPlatformApplication.Current?.Services.GetService<IDateFormattingService>() ?? new DateFormattingService();
        _metadataRepo = metadataRepo ?? IPlatformApplication.Current?.Services.GetService<IMessageMetadataRepository>() ?? new Gheychi.Infrastructure.Data.MessageMetadataRepository();

        _threadSettings = IPlatformApplication.Current?.Services.GetService<IThreadSettings>();
        _drafts = IPlatformApplication.Current?.Services.GetService<IDraftStore>();

        _thread = thread ?? ThreadItem.Empty;
        if (_thread.ThreadId > 0)
            _draft = _drafts?.Get(_thread.ThreadId)?.Text ?? string.Empty;
        _attachments.PropertyChanged += OnAttachmentsChanged;
        Pending = new PendingSends(_dateFormatter) { Send = SendHeld };
        Pending.Updated += ReconcileHeld;
        Pending.Bind(_thread.ThreadId);
        Items = [];
        Messages = [];
        // Whatever adds or removes a message can end the run of one sender.
        Messages.CollectionChanged += (_, _) => MarkSenders();

        Search = new ChatSearchState(_smsService);
        Search.Changed += RefreshSearchMarks;
        Search.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatSearchState.IsActive))
                OnPropertyChanged(nameof(IsInputBarVisible));
        };

        _ = EnsureSimInfoLoadedAsync();

        if (thread != null && thread.ThreadId > 0)
        {
            _ = LoadMessagesAsync(thread);
        }
    }

    public ThreadItem Thread
    {
        get => _thread;
        set
        {
            var previous = _thread.ThreadId;
            // What was typed belongs to the conversation being left; the box then shows the new one's own draft.
            if (value.ThreadId != previous)
                FlushDraft();

            if (!SetField(ref _thread, value))
                return;

            OnPropertyChanged(nameof(MessageHint));
            if (value.ThreadId != previous)
            {
                Attachments = new ChatAttachments();
                RestoreDraft();
                _firstPageApplied = false;
                Pending.Bind(value.ThreadId);
            }
        }
    }

    public FastObservableCollection<object> Items { get; }
    public FastObservableCollection<ChatMessage> Messages { get; }

    public ChatSearchState Search { get; }

    /// <summary>The messages of this conversation held by the send delay or scheduled for later.</summary>
    public PendingSends Pending { get; }


    // Outlines the matching bubbles. A setter that finds the same mark does nothing, so this is cheap to repeat.
    private void RefreshSearchMarks()
    {
        foreach (var message in Messages)
            message.SearchMark = Search.MarkFor(message.Id);
    }

    public string Draft
    {
        get => _draft;
        set
        {
            if (!SetField(ref _draft, value))
                return;

            Attachments.Text = value;
            if (!_restoringDraft)
                ScheduleDraftSave();
        }
    }

    // ---- Drafts ---------------------------------------------------------------------------------

    private static readonly TimeSpan DraftSaveDelay = TimeSpan.FromMilliseconds(500);
    private static ChatViewModel? _active;
    private CancellationTokenSource? _draftSave;
    private bool _restoringDraft;

    private void RestoreDraft()
    {
        if (_live && AtWork.TryGetValue(Thread.ThreadId, out var atWork))
        {
            if (atWork != Attachments)
                Attachments = atWork;
            return;
        }

        var saved = Thread.ThreadId > 0 ? _drafts?.Get(Thread.ThreadId) : null;
        _restoringDraft = true;
        try
        {
            Draft = saved?.Text ?? string.Empty;
        }
        finally
        {
            _restoringDraft = false;
        }

        if (_live && saved?.Attachments != Attachments.FolderId)
        {
            Attachments = new ChatAttachments();
            if (saved?.Attachments is { } folder)
                _ = LoadAttachmentsAsync(folder);
        }

        // One that has passed meanwhile is dropped: the message is there again to be sent.
        if (Attachments.SendAtMillis is null && saved?.SendAtMillis is { } at && !HasPassed(at))
            Attachments.SendAtMillis = at;

        Attachments.Text = Draft;
        TargetAttachments();
        // Picked when the phone had ended the app under the picker.
        if (ReferenceEquals(_active, this) && AttachmentPicker.TakeLeft(Thread.ThreadId) is { } left)
            _ = AttachAsync(attachments => attachments.AddAsync(left));
    }

    private static bool HasPassed(long? atMillis) => atMillis <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Saved a moment after the last key, not on each one.
    private void ScheduleDraftSave()
    {
        if (_drafts is null || Thread.ThreadId <= 0)
            return;

        _draftSave?.Cancel();
        _draftSave?.Dispose();
        var save = _draftSave = new CancellationTokenSource();
        _ = Task.Delay(DraftSaveDelay, save.Token).ContinueWith(
            t =>
            {
                if (!t.IsCanceled)
                    MainThread.BeginInvokeOnMainThread(FlushDraft);
            },
            TaskScheduler.Default);
    }

    /// <summary>Saves what is typed now, without waiting: the chat is closing, or the app is leaving the screen.</summary>
    public void FlushDraft()
    {
        _draftSave?.Cancel();
        _draftSave?.Dispose();
        _draftSave = null;

        // Before the chat is open and after it closed only the draft itself knows what was attached.
        if (_live)
            SaveDraft(Thread, Attachments);
        else if (_drafts is not null && Thread.ThreadId > 0)
        {
            var saved = _drafts.Get(Thread.ThreadId);
            _drafts.Save(NewDraft(Thread, _draft, saved?.Attachments, saved?.SendAtMillis));
        }
    }

    /// <summary>The open chat's draft, saved now. The app may be killed while it is in the background.</summary>
    public static void FlushActiveDraft() => _active?.FlushDraft();

    public string StickyDate
    {
        get => _stickyDate;
        set
        {
            if (_stickyDate != value)
            {
                SetField(ref _stickyDate, value);
                OnPropertyChanged(nameof(HasStickyDate));
            }
        }
    }

    public bool HasStickyDate => !string.IsNullOrWhiteSpace(_stickyDate);

    public int? FirstUnreadIndex { get; private set; }

    public Action<Action>? SafeDispatcher { get; set; }

    /// <summary>Runs a change of a row that may alter its height, with the list kept where it is.</summary>
    public Action<Action>? RowDispatcher { get; set; }

    private static readonly IBrush[] SimBadgePalette =
    [
        Palette.Brush("#0F766E"), // Teal
        Palette.Brush("#B45309"), // Amber
        Palette.Brush("#4338CA"), // Indigo
        Palette.Brush("#7C3AED"), // Purple
    ];

    public string SimText => _simSlot.ToString();

    public IBrush SimBadgeColor => SimBadgePalette[Math.Max(0, (_simSlot - 1) % SimBadgePalette.Length)];

    public bool HasMore => _hasMore;

    public static void AddToCache(long threadId, PreparedChatData data)
    {
        lock (CacheLock)
        {
            if (RecentCache.ContainsKey(threadId))
            {
                RecentCache[threadId] = data;
                CacheOrder.Remove(threadId);
                CacheOrder.Add(threadId);
                return;
            }

            if (RecentCache.Count >= 80 && CacheOrder.Count > 0)
            {
                var oldest = CacheOrder[0];
                CacheOrder.RemoveAt(0);
                RecentCache.Remove(oldest);
            }

            RecentCache[threadId] = data;
            CacheOrder.Add(threadId);
        }
    }

    public static void PreloadVisibleThreads(IEnumerable<ThreadItem> threads, ISmsService smsService, IDateFormattingService dateFormatter, int maxThreads = 15)
    {
        lock (PreloadLock)
        {
            _preloadCts?.Cancel();
            _preloadCts?.Dispose();
            _preloadCts = new CancellationTokenSource();
        }

        var ct = _preloadCts.Token;
        _ = Task.Run(async () =>
        {
            List<ThreadItem> pending;
            lock (CacheLock)
                pending = threads.Where(thread => !RecentCache.ContainsKey(thread.ThreadId)).Take(maxThreads).ToList();

            try
            {
                // A few at a time, in the order given (the ones in view first). The open chat's own query has priority
                // (opening cancels this), so the warm-up only stays out of the way of the finger.
                await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (thread, token) =>
                {
                    await UserActivity.WaitForIdleAsync(150, token);

                    try
                    {
                        var generation = CurrentCacheGeneration();
                        var loader = new ChatViewModel(null, smsService, dateFormatter);
                        var data = await loader.FetchMessagesAsync(thread, RecentPageSize, cancellationToken: token);

                        // Empty means the provider failed (a thread always has messages); caching it
                        // would open that chat blank. A bumped generation means a message arrived
                        // while this was being read, so the page is already stale.
                        if (!token.IsCancellationRequested && data.RawCount > 0 && generation == CurrentCacheGeneration())
                            AddToCache(thread.ThreadId, data);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
        }, ct);
    }

    /// <summary>
    /// Starts reading a notified conversation the moment its tap arrives, in parallel with the app starting up
    /// or resuming, so the chat opens with its messages already cached. Returns the conversation's unread count.
    /// </summary>
    public static Task<int> PrepareLaunchAsync(ChatLaunchRequest request) =>
        Task.Run(async () =>
        {
            var unread = ConversationReader.CountUnread(Platform.AppContext, request.ThreadId);

            var services = IPlatformApplication.Current?.Services;
            var smsService = services?.GetService<ISmsService>();
            if (smsService is null)
                return unread;

            try
            {
                var dateFormatter = services!.GetService<IDateFormattingService>() ?? new DateFormattingService();
                var generation = CurrentCacheGeneration();
                var thread = ThreadItem.ForConversation(request.ThreadId, request.SubId, request.Name, request.Address);
                var loader = new ChatViewModel(null, smsService, dateFormatter);

                // The hint widens the page when more is unread than one page holds, so the divider is found.
                var data = await loader.FetchMessagesAsync(thread, RecentPageSize, unreadHint: unread);
                if (data.RawCount > 0 && generation == CurrentCacheGeneration())
                    AddToCache(request.ThreadId, data);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Prepare notified chat failed: {ex}");
            }

            return unread;
        });

    public static bool TryGetCached(long threadId, out PreparedChatData? data)
    {
        lock (CacheLock)
        {
            if (RecentCache.TryGetValue(threadId, out data))
            {
                CacheOrder.Remove(threadId);
                CacheOrder.Add(threadId);
                return true;
            }
            return false;
        }
    }

    private static int _cacheGeneration;

    private static int CurrentCacheGeneration()
    {
        lock (CacheLock)
        {
            return _cacheGeneration;
        }
    }

    public static void InvalidateCache()
    {
        lock (CacheLock)
        {
            _cacheGeneration++;
            RecentCache.Clear();
            CacheOrder.Clear();
        }
    }

    /// <summary>
    /// A message arrived in, or an action changed, one conversation: its cached page is stale, the others are not.
    /// The generation still moves, so a read-ahead that was running during the change is not cached.
    /// </summary>
    public static void InvalidateThread(long threadId)
    {
        lock (CacheLock)
        {
            _cacheGeneration++;
            RecentCache.Remove(threadId);
            CacheOrder.Remove(threadId);
        }
    }

    /// <summary>Drops one thread's cached page (e.g. after it was marked read, so the unread divider is not replayed).</summary>
    public static void EvictCache(long threadId)
    {
        lock (CacheLock)
        {
            RecentCache.Remove(threadId);
            CacheOrder.Remove(threadId);
        }
    }

    // The day header the row sits under. Read from the list itself, so rows added, removed or
    // prepended since the page was built can never leave it pointing at the wrong day.
    public string GetDateForIndex(int firstVisibleIndex)
    {
        for (var i = Math.Min(firstVisibleIndex, Items.Count - 1); i >= 0; i--)
        {
            if (Items[i] is DateSeparatorItem separator)
                return separator.Text;
        }

        return StickyDate;
    }

    public async Task<PreparedChatData> FetchMessagesAsync(ThreadItem thread, int? limit = RecentPageSize, SmsPageCursor? olderThan = null, CancellationToken cancellationToken = default, int unreadHint = 0)
    {
        await EnsureSimInfoLoadedAsync();
        var slotMap = _simSlotMap;

        // The inbox row is marked read before the fetch runs, so the unread count it had when
        // tapped comes in as a hint.
        var unread = Math.Max(unreadHint, thread.IsUnread ? thread.Count : 0);
        var fetchLimit = limit;
        if (olderThan is null && unread > (limit ?? RecentPageSize))
        {
            fetchLimit = Math.Min(unread + 10, 100);
        }

        var rawMessages = await _smsService.GetMessagesAsync(thread.ThreadId, fetchLimit, olderThan, cancellationToken);
        var now = DateTime.Now;
        var culture = CultureInfo.CurrentUICulture;

        DateTime? lastDate = null;
        var newItems = new List<object>(rawMessages.Count * 2);
        var newMessages = new List<ChatMessage>(rawMessages.Count);
        int? firstUnreadIndex = null;
        var unreadInserted = false;

        // Every photo is a file to open for its size: one by one, a jump far back would wait for hundreds.
        Parallel.ForEach(
            rawMessages.SelectMany(m => m.Mms?.Attachments ?? []).Where(a => a.Kind == MmsAttachmentKind.Photo),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            photo => MmsImages.Measure(photo));

        foreach (var msg in rawMessages)
        {
            if (lastDate == null || msg.Timestamp.Date != lastDate.Value.Date)
            {
                newItems.Add(new DateSeparatorItem(_dateFormatter.FormatDateSeparator(msg.Timestamp, now, culture)));
                lastDate = msg.Timestamp.Date;
            }

            if (!unreadInserted && !msg.IsRead && !msg.IsOutgoing)
            {
                unreadInserted = true;
                firstUnreadIndex = newItems.Count;
                var unreadLabel = Localization.LocalizationManager.Instance["Chat_UnreadMessages"];
                newItems.Add(new UnreadSeparatorItem(unreadLabel));
            }

            var chatMsg = await ToChatMessageAsync(msg, thread.IsGroup, now, culture, cancellationToken);
            chatMsg.IsSelectionMode = olderThan is not null && _isSelectionMode;

            newItems.Add(chatMsg);
            newMessages.Add(chatMsg);
        }

        if (olderThan is null)
        {
            var lastIncoming = newMessages.LastOrDefault(m => !m.IsOutgoing);
            if (lastIncoming != null)
                lastIncoming.IsLastMessage = true;
        }

        var lastSep = newItems.OfType<DateSeparatorItem>().LastOrDefault();
        var sticky = lastSep?.Text ?? _dateFormatter.FormatStickyDate(now, now, culture);
        // A thread opened externally or on a cold start can arrive with SubId=0 before inbox metadata loads:
        // prefer the newest message's SIM in that thread before falling back to Settings' default SIM.
        var messageSubId = rawMessages.LastOrDefault(m => m.SubId > 0)?.SubId ?? 0;
        var effectiveSubId = thread.SubId > 0 ? thread.SubId : messageSubId;
        var threadSlot = SlotOf(effectiveSubId, slotMap) ?? SlotOf(Services.AppPreferences.DefaultSubId, slotMap) ?? 1;

        // Reaction SMS are folded away, so paging has to count the provider rows that were read.
        return new PreparedChatData(newItems, newMessages, sticky, threadSlot, firstUnreadIndex, SmsMessagePage.RawCountOf(rawMessages), effectiveSubId,
            SmsMessagePage.OldestOf(rawMessages));
    }

    // Off the UI thread: links are looked for, and photos are opened for their size.
    private async Task<ChatMessage> ToChatMessageAsync(SmsMessage msg, bool isInGroup, DateTime now, CultureInfo culture, CancellationToken token)
    {
        var mms = msg.Mms;
        var contact = mms is null ? ContactCard.FromSmsText(msg.Body)
            : mms.State == MmsDownloadState.Complete && mms.Attachments is [{ Kind: MmsAttachmentKind.Contact } card] ? ContactCard.FromVCard(card.Text)
            : null;
        // Nobody to write to or call: it is only a file then.
        if (contact is { Numbers.Count: 0 })
            contact = null;

        var photos = new List<SizedPhoto>();
        var files = new List<MmsAttachment>();
        foreach (var attachment in contact is null ? mms?.Attachments ?? [] : [])
        {
            token.ThrowIfCancellationRequested();
            var photo = attachment.Kind == MmsAttachmentKind.Photo ? MmsImages.Measure(attachment) : null;
            if (photo is { Width: > 0 })
                photos.Add(photo);
            else
                files.Add(photo?.File ?? attachment);
        }

        // The text of a contact's SMS is its card.
        var text = mms is null ? contact is null ? msg.Body : string.Empty : MmsRows.Shown(msg.Body);

        // A code is only offered while it is fresh, on a message that came in.
        var links = TextLinker.Find(text);
        var code = !msg.IsOutgoing && links is not null && now - msg.Timestamp <= OtpDetector.FreshFor
            ? TextLinker.FindOtp(text, links)
            : null;

        var sender = isInGroup && !msg.IsOutgoing && msg.Address.Length > 0 ? msg.Address : null;
        return new ChatMessage
        {
            Id = msg.Id,
            Sender = sender,
            SenderName = sender is null ? string.Empty
                : await _smsService.FindContactNameAsync(sender) ?? PhoneNumberNormalizer.FormatDisplay(sender),
            Timestamp = msg.Timestamp,
            Body = msg.Body,
            Mms = mms,
            Contact = contact,
            SavedName = contact is null ? null : await FindSavedNameAsync(contact),
            Photos = photos,
            Lines = mms is null || contact is not null ? []
                : ChatMessage.LinesOf(mms, files, isEmpty: msg.Body.Length == 0 && mms.Attachments.Count == 0, msg.IsOutgoing, _dateFormatter),
            Links = links,
            EmojiCount = mms is null or { State: MmsDownloadState.Complete, Attachments.Count: 0 } ? EmojiText.BigCount(text) : 0,
            CopyableCode = code?.Code,
            IsDynamicPassword = code?.Kind == OtpKind.DynamicPassword,
            IsOutgoing = msg.IsOutgoing,
            IsSent = msg.IsSent,
            IsDelivered = msg.IsDelivered,
            HasFailed = msg.HasFailed,
            IsUnconfirmed = msg.IsUnconfirmed,
            Time = _dateFormatter.FormatMessageTime(msg.Timestamp, culture),
            IsUnread = !msg.IsRead,
            IsStarred = msg.IsStarred,
            ReactionEmoji = msg.Reaction,
            SubId = msg.SubId,
            SimSlot = ResolveSlot(msg.SubId, _simSlotMap),
            CarrierName = ResolveCarrier(msg.SubId, _simCarrierMap),
            IsDualSim = _isDualSim ?? false
        };
    }

    private async Task<string?> FindSavedNameAsync(ContactCard contact)
    {
        foreach (var number in contact.Numbers.Take(ContactCard.MaxNumbers))
        {
            if (await _smsService.FindContactNameAsync(number) is { } name)
                return name;
        }

        return null;
    }

    private Task<PreparedChatData?>? _prefetchTask;
    private CancellationTokenSource? _prefetchCts;
    private long _prefetchThreadId;
    private SmsPageCursor? _prefetchCursor;

    // The oldest row loaded so far: the next older page is read from below it.
    private SmsPageCursor? _oldest;

    public static int PageSize => RecentPageSize;

    public void ResetForOpen()
    {
        try { _prefetchCts?.Cancel(); } catch { }
        _prefetchCts?.Dispose();
        _prefetchCts = null;
        _hasMore = true;
        _loadedCount = 0;
        _oldest = null;
        _prefetchTask = null;
        _prefetchCursor = null;
        _prefetchThreadId = 0;
        _held.Clear();
        _leaving.Clear();
        _missedChanges.Clear();
        _firstPageApplied = false;
        FirstUnreadIndex = null;
        _simChosenForOpen = false;
        ExitSelectionMode();
    }

    // Set when the chat was opened with a SIM the user picked (compose): the messages arriving after must not replace it.
    private bool _simChosenForOpen;

    public void ChooseSim(int slot, int subId)
    {
        _simChosenForOpen = true;
        SelectSim(slot, subId);
    }

    public void StartPrefetchOlder()
    {
        // NOTE: no _loadingOlder check here on purpose. This method only queues
        // a background fetch; it is called from inside LoadOlderAsync while
        // _loadingOlder is still set, and gating on it broke the prefetch chain
        // after page 2 (every later page became a cold fetch mid-scroll).
        if (!_hasMore || _oldest is not { } below)
            return;

        var thread = Thread;
        if (thread.ThreadId <= 0)
            return;

        if (_prefetchTask != null)
        {
            if (_prefetchThreadId == thread.ThreadId)
                return; // already fetching ahead for this thread
            // Stale fetch for a previous thread — cancel and replace.
            try { _prefetchCts?.Cancel(); } catch { }
            _prefetchTask = null;
            _prefetchCursor = null;
        }

        _prefetchThreadId = thread.ThreadId;
        _prefetchCursor = below;
        _prefetchCts?.Dispose();
        _prefetchCts = new CancellationTokenSource();
        var ct = _prefetchCts.Token;
        _prefetchTask = Task.Run(async () =>
        {
            try
            {
                return await FetchMessagesAsync(thread, RecentPageSize, below, ct);
            }
            catch
            {
                return null;
            }
        }, ct);
    }

    public static void CancelPreload()
    {
        lock (PreloadLock)
        {
            _preloadCts?.Cancel();
        }
    }

    private async Task EnsureSimInfoLoadedAsync()
    {
        Task task;
        lock (SimInitLock)
        {
            if (_simSlotMap != null && _simCarrierMap != null && _isDualSim.HasValue && _activeSims != null)
                return;

            _simLoadTask ??= Task.Run(async () =>
            {
                try
                {
                    var slotMap = await _smsService.GetSimSlotMapAsync();
                    var carrierMap = await _smsService.GetSimCarrierMapAsync();
                    var isDual = await _smsService.IsDualSimAsync();
                    var simList = await _smsService.GetActiveSimsAsync();
                    _simSlotMap = slotMap;
                    _simCarrierMap = carrierMap;
                    _isDualSim = isDual;
                    _activeSims = simList;
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        OnPropertyChanged(nameof(ActiveSims));
                        UpdateMessageSimSlots();
                    });
                }
                catch
                {
                }
            });
            task = _simLoadTask;
        }

        try
        {
            await task;
        }
        catch
        {
        }
    }

    private void UpdateMessageSimSlots()
    {
        var isDual = _isDualSim ?? false;
        var slotMap = _simSlotMap;
        var carrierMap = _simCarrierMap;

        foreach (var item in Items)
        {
            if (item is ChatMessage msg)
            {
                msg.IsDualSim = isDual;
                var slot = ResolveSlot(msg.SubId, slotMap);
                msg.SimSlot = slot;
                var carrier = ResolveCarrier(msg.SubId, carrierMap);
                if (!string.IsNullOrWhiteSpace(carrier))
                    msg.CarrierName = carrier;
            }
        }
    }

    private static int? SlotOf(int subId, IReadOnlyDictionary<int, int>? map) =>
        subId > 0 && map != null && map.TryGetValue(subId, out var slot) ? slot : null;

    private static int ResolveSlot(int subId, IReadOnlyDictionary<int, int>? map)
    {
        // No sub id recorded: the message could have come through either SIM.
        if (subId <= 0)
            return 0;
        if (map != null && map.TryGetValue(subId, out var slot))
            return slot;
        // Not a SIM in the phone now (removed, or a vendor's own id): there is no slot to name.
        if (map is { Count: > 0 })
            return 0;
        return subId > 1 ? 2 : 1;
    }

    private static string? ResolveCarrier(int subId, IReadOnlyDictionary<int, string>? carrierMap)
    {
        if (carrierMap == null || carrierMap.Count == 0)
            return null;
        // Keyed by sub id: looking up the slot number would name whichever SIM has that id.
        if (subId > 0 && carrierMap.TryGetValue(subId, out var carrier) && !string.IsNullOrWhiteSpace(carrier))
            return carrier;
        return null;
    }

    public void ToggleSimTag(ChatMessage message)
    {
        message.ToggleRevealed();
    }

    public void ApplyMessages(PreparedChatData data, int rawCount)
    {
        var threadSubId = Thread.SubId > 0 ? Thread.SubId : data.SimSubId;
        if (!_simChosenForOpen)
            SelectSim(data.SimSlot, threadSubId);

        FirstUnreadIndex = data.FirstUnreadIndex;
        _loadedCount = rawCount;
        _oldest = data.Oldest;
        _hasMore = rawCount >= RecentPageSize;

        var isDual = _isDualSim ?? false;
        var slotMap = _simSlotMap;
        var carrierMap = _simCarrierMap;

        foreach (var item in data.Items)
        {
            if (item is ChatMessage msg)
            {
                msg.IsSelectionMode = _isSelectionMode;
                if (!_isSelectionMode)
                    msg.IsSelected = false;
                msg.IsDualSim = isDual;
                var slot = ResolveSlot(msg.SubId, slotMap);
                msg.SimSlot = slot;
                var carrier = ResolveCarrier(msg.SubId, carrierMap);
                if (!string.IsNullOrWhiteSpace(carrier))
                    msg.CarrierName = carrier;
            }
        }

        var lastIncoming = data.Messages.LastOrDefault(m => !m.IsOutgoing);
        if (lastIncoming != null)
            lastIncoming.IsLastMessage = true;

        Items.Reset(data.Items);
        Messages.Reset(data.Messages);
        StickyDate = data.StickyDate;
        _firstPageApplied = true;
        ShowHeldBubbles();
        ApplyPreferredSim();
        if (Search.IsActive)
            RefreshSearchMarks();
        QueueMissedChanges();

        // Pre-warm the NEXT page right away, in the background, so history is
        // already in memory long before the user scrolls up to it.
        // StartPrefetchOlder is idempotent — safe to call unconditionally.
        StartPrefetchOlder();
    }

    public async Task LoadMessagesAsync(ThreadItem thread)
    {
        Thread = thread;

        if (TryGetCached(thread.ThreadId, out var cached) && cached is not null)
        {
            ApplyMessages(cached, cached.RawCount);
            return;
        }

        var data = await Task.Run(() => FetchMessagesAsync(thread));
        ApplyMessages(data, data.RawCount);
    }

    /// <summary>
    /// Loads older history until the message <paramref name="row"/> rows from the newest is in the list (search jumps to
    /// messages that were never scrolled to). The gap is read in one query and prepended once. False if the history ends first.
    /// </summary>
    public async Task<bool> EnsureLoadedThroughAsync(int row)
    {
        for (var attempt = 0; row >= _loadedCount && attempt < 50; attempt++)
        {
            if (_loadingOlder)
            {
                // A scroll-triggered page is in flight; its result changes what is still missing.
                await Task.Delay(40);
                continue;
            }

            if (!_hasMore)
                return false;

            await LoadOlderAsync(minRows: row - _loadedCount + 1);
        }

        return row < _loadedCount;
    }

    public async Task<bool> LoadOlderAsync(int minRows = 0)
    {
        if (_loadingOlder || !_hasMore)
            return false;

        // Capture the thread up front: if the user opens a different chat while
        // this fetch is in flight, the result must be discarded, never prepended
        // into the new thread's list.
        var threadId = Thread.ThreadId;
        _loadingOlder = true;
        try
        {
            PreparedChatData? page = null;
            var pending = _prefetchTask;
            var pendingCursor = _prefetchCursor;
            if (pending != null)
            {
                _prefetchTask = null;
                _prefetchCursor = null;
                try
                {
                    // Only reuse the prefetched page if it still belongs to this
                    // thread and the list hasn't moved past it.
                    page = (_prefetchThreadId == Thread.ThreadId && pendingCursor == _oldest && minRows <= RecentPageSize)
                        ? await pending
                        : null;
                }
                catch
                {
                    page = null;
                }
            }

            if (page is null)
            {
                if (_oldest is not { } below)
                {
                    _hasMore = false;
                    return false;
                }

                var current = Thread;
                var limit = Math.Max(RecentPageSize, minRows);
                page = await Task.Run(() => FetchMessagesAsync(current, limit, below));
            }

            if (page == null || page.RawCount == 0)
            {
                _hasMore = false;
                return false;
            }

            var count = page.RawCount;
            // Guard runs INSIDE the main-thread lambda: Thread is only ever
            // reassigned on the main thread too, so this check is race-free.
            // A stale page can never land in a newly opened chat's list.
            var stillCurrent = false;
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                stillCurrent = Thread.ThreadId == threadId;
                if (stillCurrent)
                {
                    if (SafeDispatcher != null)
                        SafeDispatcher(() => PrependOlder(page, count));
                    else
                        PrependOlder(page, count);
                }
            });
            if (!stillCurrent)
                return false;

            // Chain the NEXT page immediately so history stays one step ahead
            // of the fling. Idempotent — safe to call unconditionally.
            StartPrefetchOlder();

            return true;
        }
        finally
        {
            _loadingOlder = false;
        }
    }

    private void PrependOlder(PreparedChatData page, int rawCount)
    {
        _loadedCount += rawCount;
        _oldest = page.Oldest ?? _oldest;
        if (rawCount < RecentPageSize)
            _hasMore = false;

        // A day split across two pages: the page ends with that day's messages and the list
        // already starts with the same day's separator. Keep the page's (it sits above the day's
        // first message) and drop the list's, otherwise the day shows two headers. Compared by
        // date: the header text carries the time of the day's first row, so it differs per page.
        var dropHead = page.Messages.Count > 0 && Messages.Count > 0 &&
            Items.Count > 0 && Items[0] is DateSeparatorItem &&
            page.Messages[^1].Timestamp.Date == Messages[0].Timestamp.Date;
        if (dropHead)
            Items.RemoveAt(0);

        // Incremental prepend: single range-insert notification so the
        // RecyclerView shifts existing rows instead of rebinding everything.
        Items.PrependRange(page.Items);
        Messages.PrependRange(page.Messages);
        if (Search.IsActive)
            RefreshSearchMarks();

        EvictCache(Thread.ThreadId);
        QueueMissedChanges();
    }

    private int _simSubId;

    /// <summary>Of the one person an SMS goes to; empty for a group, which gets none.</summary>
    private string SendAddress => PhoneNumberNormalizer.ToSendAddress(Thread.Phone);

    private int ResolveSubId(int messageSubId) =>
        SimResolver.ResolveSendSubId(messageSubId, _simSubId, _simSlot, _simSlotMap);

    public void ToggleSim()
    {
        var sims = ActiveSims;
        if (sims.Count <= 1)
            return;

        var currentIndex = 0;
        for (var i = 0; i < sims.Count; i++)
        {
            if (sims[i].SlotIndex == _simSlot)
            {
                currentIndex = i;
                break;
            }
        }
        var next = sims[(currentIndex + 1) % sims.Count];
        SelectSim(next.SlotIndex, next.SubId);
    }

    /// <summary>A SIM the user chose for this conversation wins over the one its last message used, while that SIM is still in the phone.</summary>
    private void ApplyPreferredSim()
    {
        var preferred = _threadSettings?.GetPreferredSubId(Thread.ThreadId) ?? 0;
        if (preferred <= 0 || _simChosenForOpen)
            return;

        var sim = ActiveSims.FirstOrDefault(s => s.SubId == preferred);
        if (sim is not null)
            SelectSim(sim.SlotIndex, sim.SubId);
    }

    public void SelectSim(int slot, int subId = 0)
    {
        if (slot <= 0)
            return;
        _simSlot = slot;
        // The SIM now in that slot, not the subscription the conversation last used: that one may be a SIM since removed.
        _simSubId = ActiveSims.FirstOrDefault(s => s.SlotIndex == slot)?.SubId
            ?? (subId > 0 ? subId : (_simSlotMap != null ? _simSlotMap.FirstOrDefault(kvp => kvp.Value == slot).Key : slot));
        OnPropertyChanged(nameof(SimText));
        OnPropertyChanged(nameof(SimBadgeColor));
        TargetAttachments();
    }

    /// <summary>False for a sender name: nothing can answer it, so the box is replaced by a notice.</summary>
    public bool CanReply => Thread.IsGroup || ThreadProfileActions.CanReply(Thread.Phone);

    /// <summary>What the empty message box says.</summary>
    public string MessageHint => Localization.LocalizationManager.Instance[Thread.IsGroup ? "Group_MessageHint" : "Chat_MessageHint"];

    public async void Send()
    {
        if (!CanReply || string.IsNullOrWhiteSpace(Draft))
            return;

        var text = Draft.Trim();
        Draft = string.Empty;
        FlushDraft();

        var subId = ResolveSubId(0);
        // Held for the send delay, the message goes out when it ends; Undo brings it back as a draft until then.
        // Its bubble is shown at once (sending) and is the one that goes on to be sent.
        if (Pending.Hold(Thread.ThreadId, SendAddress, text, subId, Gheychi.App.Services.AppPreferences.SendDelaySeconds) is { } heldId)
        {
            _held[heldId] = AddHeldBubble(text, subId, DateTime.Now);
            return;
        }

        await SendNowAsync(text, subId);
    }

    // Message ids of the delay (not row ids) to the bubbles shown for them.
    private readonly Dictionary<string, ChatMessage> _held = [];

    // The first page of the open conversation is in the list (possibly empty): newer rows may be appended to it.
    private bool _firstPageApplied;

    private ChatMessage AddHeldBubble(string text, int subId, DateTime at, IReadOnlyList<AttachmentItem>? items = null)
    {
        var bubble = NewOutgoingBubble(text, subId, at, items);
        bubble.IsHeld = true;
        AppendMessage(bubble);
        return bubble;
    }

    // The conversation was bound again: what is still held is shown under what was read.
    private void ShowHeldBubbles()
    {
        _held.Clear();
        foreach (var message in Pending.Held())
            _held[message.Id] = AddHeldBubble(message.Text, message.SubId, DateTime.Now, ItemsOf(message));
    }

    // A message was sent without this chat (the alarm behind the delay): its bubble is replaced by the stored row.
    private void ReconcileHeld()
    {
        if (_held.Count == 0)
            return;

        var waiting = Pending.Held().Select(m => m.Id).ToHashSet();
        var gone = _held.Where(pair => !waiting.Contains(pair.Key)).ToList();
        if (gone.Count == 0)
            return;

        foreach (var (id, bubble) in gone)
        {
            _held.Remove(id);
            if (bubble.Mms is not null || Thread.IsGroup)
            {
                _leaving.Add(bubble);
                continue;
            }

            Items.Remove(bubble);
            Messages.Remove(bubble);
        }

        RemoveEmptyDaySeparators();
        _ = RefreshNewestAsync();
    }

    /// <summary>Why a failed message failed, when it was recorded; null for messages still held (no row yet) or sent by another app.</summary>
    public string? FailureReasonOf(ChatMessage message) =>
        message.Id > 0 && !message.IsHeld ? _smsService.GetFailureReason(message.Id) : null;

    /// <summary>Takes the held messages back into the box, ahead of what has been typed since.</summary>
    public void UndoHeld()
    {
        var taken = Pending.Undo();
        foreach (var message in taken)
        {
            if (_held.Remove(message.Id, out var bubble))
            {
                Items.Remove(bubble);
                Messages.Remove(bubble);
            }
        }

        RemoveEmptyDaySeparators();
        if (taken.Any(m => m.IsMultimedia))
        {
            _ = TakeBackAsync(taken);
            return;
        }

        var text = string.Join("\n", taken.Select(m => m.Text));
        if (text.Length > 0)
            Draft = string.IsNullOrEmpty(Draft) ? text : text + "\n" + Draft;
    }

    /// <summary>Schedules what is in the box for <paramref name="atMillis"/>; false when there is nothing to send or nowhere to keep it.</summary>
    public bool ScheduleDraft(long atMillis)
    {
        if (!CanSend() || !Pending.Schedule(
                Thread.ThreadId, ScheduledMessage.AddressOf(Recipients), Draft.Trim(), ResolveSubId(0), atMillis, Attachments.FolderId))
            return false;

        EmptyBox();
        return true;
    }

    // A message the delay or the schedule let go. In its own conversation it is shown and sent like a typed one; if the
    // chat moved to another conversation meanwhile, it is only sent.
    private void SendHeld(ScheduledMessage message)
    {
        // In a group it is an SMS from before groups were known, for the one person it names: what is for all goes by MMS.
        if (message.ThreadId != Thread.ThreadId || Thread.IsGroup)
        {
            _ = SendElsewhereAsync(message);
            return;
        }

        // The bubble shown since the message was typed goes on to be sent; without one (the chat was bound again) it is added now.
        _held.Remove(message.Id, out var bubble);
        _ = SendHeldHereAsync(message, bubble);
        MessagesAppended?.Invoke();
    }

    // The chat may have been left while the message was held, and the inbox was read then, before this row existed:
    // it is told once the message is stored.
    private async Task SendHeldHereAsync(ScheduledMessage message, ChatMessage? bubble)
    {
        try
        {
            await SendNowAsync(message.Text, message.SubId, bubble);
        }
        finally
        {
            MainThread.BeginInvokeOnMainThread(() => NotificationActionReceiver.RaiseThreadsChanged(message.ThreadId));
        }
    }

    private async Task SendElsewhereAsync(ScheduledMessage message)
    {
        try
        {
            // In the conversation's thread, as ScheduledSendReceiver does.
            var rowId = await _smsService.QueueOutgoingAsync(message.Address, message.Text, message.SubId, message.ThreadId);
            await _smsService.SendSmsAsync(message.Address, message.Text, message.SubId, rowId);
            MainThread.BeginInvokeOnMainThread(() => NotificationActionReceiver.RaiseThreadsChanged(message.ThreadId));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Sending a held message failed: {ex}");
        }
    }

    private ChatMessage NewOutgoingBubble(string text, int subId, DateTime at, IReadOnlyList<AttachmentItem>? items = null) => new()
    {
        Body = text,
        Mms = items is { Count: > 0 } ? new MmsContent(null, ShownOf(items)) : null,
        Lines = ShownOf(items ?? []).Select(file => ChatMessage.LineOf(file, isOutgoing: true) with { File = null }).ToList(),
        Links = TextLinker.Find(text),
        EmojiCount = EmojiText.BigCount(text),
        IsOutgoing = true,
        IsDelivered = false,
        Time = _dateFormatter.FormatMessageTime(at, CultureInfo.CurrentUICulture),
        // Kept so a retry goes out on the SIM this was sent with, not on whichever one is selected by then.
        SubId = subId,
        SimSlot = _simSlot,
        IsDualSim = _isDualSim ?? false,
        Timestamp = at
    };

    // With a <paramref name="heldBubble"/> the message already on screen is the one sent, so it does not appear twice.
    private async Task SendNowAsync(string text, int subId, ChatMessage? heldBubble = null)
    {
        var outgoingMsg = heldBubble ?? NewOutgoingBubble(text, subId, DateTime.Now);
        if (heldBubble is null)
            AppendMessage(outgoingMsg);
        else
        {
            // Stored now, so it carries the time the row will have.
            heldBubble.IsHeld = false;
            heldBubble.Timestamp = DateTime.Now;
            heldBubble.Time = _dateFormatter.FormatMessageTime(heldBubble.Timestamp, CultureInfo.CurrentUICulture);
        }

        EvictCache(Thread.ThreadId);

        await DeliverAsync(outgoingMsg, text, subId, storeFirst: true);
    }

    /// <summary>
    /// True when the same text is still on its way, or its outcome is unknown: sending it again because it seems stuck
    /// is how a message reaches the recipient twice.
    /// </summary>
    public bool IsUnsettled(string text)
    {
        text = text.Trim();
        return text.Length > 0 && Messages.Any(m => (m.IsSending || m.IsUnconfirmed) && m.Body == text);
    }

    public async void Retry(ChatMessage message)
    {
        // To everyone it was for, whatever this conversation can answer.
        if (MmsRowId.IsMms(message.Id))
        {
            await RetryMmsAsync(message);
            return;
        }

        if (!CanReply)
            return;

        // Another app's text to one member of the group. It is not known to which: back in the box it can go to everyone.
        if (Thread.IsGroup)
        {
            Draft = string.IsNullOrWhiteSpace(Draft) ? message.Body : Draft + "\n" + message.Body;
            return;
        }

        message.HasFailed = false;
        message.IsUnconfirmed = false;
        message.IsSent = false;
        message.IsDelivered = false;

        // The message's own SIM, not whichever SIM is selected now.
        await DeliverAsync(message, message.Body, ResolveSubId(message.SubId), storeFirst: message.Id <= 0);
    }

    // Shared by Send and Retry. The message is stored as outgoing before it is sent, so a killed
    // process or a slow radio leaves it in the history instead of losing it; a retry reuses the
    // stored row instead of adding a second one.
    private async Task DeliverAsync(ChatMessage message, string text, int subId, bool storeFirst)
    {
        // async void callers: an exception escaping here would kill the process.
        var result = SmsSendResult.Failed;
        try
        {
            var address = SendAddress;
            var threadId = Thread.ThreadId;
            if (storeFirst)
            {
                // One at a time, so several messages released together are stored in the order they were typed.
                long rowId;
                await _queueGate.WaitAsync();
                try
                {
                    rowId = await _smsService.QueueOutgoingAsync(address, text, subId, threadId);
                }
                finally
                {
                    _queueGate.Release();
                }

                if (rowId > 0)
                {
                    message.Id = rowId;
                    // A new newest row: one more row from the newest is in the list.
                    ShiftLoadedCount(1);
                }
            }

            result = await _smsService.SendSmsAsync(address, text, subId, message.Id);
        }
        catch (Exception)
        {
        }

        EvictCache(Thread.ThreadId);

        // Pending: no answer yet, the bubble stays "sending" and the final result arrives through
        // OutgoingUpdated when the radio reports (or the stored state is picked up on reopen).
        switch (result)
        {
            case SmsSendResult.Sent:
                message.IsSent = true;
                break;
            case SmsSendResult.Failed:
                message.HasFailed = true;
                break;
        }
    }

    private void OnOutgoingUpdated(long rowId, long threadId, bool ok)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            foreach (var message in Messages)
            {
                if (message.Id != rowId)
                    continue;

                message.IsSent = ok;
                message.HasFailed = !ok;
                message.IsUnconfirmed = false;
                break;
            }
        });
    }

    private void OnDelivered(long rowId, long threadId)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            foreach (var message in Messages)
            {
                if (message.Id != rowId)
                    continue;

                message.IsDelivered = true;
                break;
            }
        });
    }

    private void OnDeliveryFailed(long rowId, long threadId)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            foreach (var message in Messages)
            {
                if (message.Id != rowId)
                    continue;

                message.IsDelivered = false;
                message.HasFailed = true;
                break;
            }
        });
    }

    // ---- Live updates while the chat is open --------------------------------------------------

    private bool _live;
    private bool _refreshing;
    private bool _refreshAgain;

    /// <summary>Raised after messages were appended to the open chat (so the view can follow them).</summary>
    public event Action? MessagesAppended;

    /// <summary>In the small window the app's own chat, if one is open behind it, stays the active one.</summary>
    public void StartLiveUpdates(bool inWindow = false)
    {
        if (_live)
            return;

        _live = true;
        if (!inWindow)
            _active = this;
        SmsDeliverReceiver.SmsReceived += OnIncomingSms;
        // A held message sent by the alarm while the app was away: its bubble is gone, and only this brings the row in.
        NotificationActionReceiver.ThreadsChanged += OnIncomingSms;
        SmsSendTracker.OutgoingUpdated += OnOutgoingUpdated;
        SmsSendTracker.Delivered += OnDelivered;
        SmsSendTracker.DeliveryFailed += OnDeliveryFailed;
        MmsEvents.RowChanged += OnMmsRowChanged;

        if (HasPassed(Attachments.SendAtMillis))
            Attachments.SendAtMillis = null;
        RestoreDraft();
    }

    public void StopLiveUpdates()
    {
        if (!_live)
            return;

        FlushDraft();
        if (ReferenceEquals(_active, this))
            _active = null;
        _live = false;
        SmsDeliverReceiver.SmsReceived -= OnIncomingSms;
        NotificationActionReceiver.ThreadsChanged -= OnIncomingSms;
        SmsSendTracker.OutgoingUpdated -= OnOutgoingUpdated;
        SmsSendTracker.Delivered -= OnDelivered;
        SmsSendTracker.DeliveryFailed -= OnDeliveryFailed;
        MmsEvents.RowChanged -= OnMmsRowChanged;
    }

    private void OnIncomingSms(long threadId)
    {
        // A message for another conversation changes nothing in this one.
        if (threadId > 0 && threadId != Thread.ThreadId)
            return;

        _ = RefreshNewestAsync();
    }

    private int _rowChanges;

    // Changes of rows that are not in the list: a page that is being read, or waits for the chat to slide in, may still
    // bring the row in as it was.
    private readonly List<(long OldId, long NewId)> _missedChanges = [];

    private void OnMmsRowChanged(long threadId, long oldId, long newId)
    {
        InvalidateThread(threadId);
        if (threadId != Thread.ThreadId)
            return;

        _rowChanges++;

        if (oldId <= 0)
            _ = RefreshNewestAsync();
        else if (Messages.All(m => m.Id != oldId))
            _missedChanges.Add((oldId, newId));
        else
            ChangeRow(oldId, newId);
    }

    private void ChangeRow(long oldId, long newId)
    {
        if (newId <= 0)
            RemoveRow(oldId);
        else
            _ = ReplaceRowAsync(Thread.ThreadId, oldId, newId);
    }

    // Afterwards, not at once: the list has just got its rows, and is about to be scrolled by their numbers.
    private void QueueMissedChanges()
    {
        if (_missedChanges.Count > 0)
            MainThread.BeginInvokeOnMainThread(ApplyMissedChanges);
    }

    private void ApplyMissedChanges()
    {
        foreach (var change in _missedChanges.Where(c => Messages.Any(m => m.Id == c.OldId)).ToList())
        {
            _missedChanges.Remove(change);
            ChangeRow(change.OldId, change.NewId);
        }
    }

    private void RemoveRow(long id)
    {
        if (Messages.FirstOrDefault(m => m.Id == id) is not { } message)
            return;

        InPlace(() =>
        {
            Items.Remove(message);
            Messages.Remove(message);
            RemoveEmptyDaySeparators();
        });
        ShiftLoadedCount(-1);
        UpdateSelectedCount();
    }

    /// <summary>A download started, failed or finished: the row is read again and takes the place of the one on screen.</summary>
    private async Task ReplaceRowAsync(long threadId, long oldId, long newId)
    {
        try
        {
            var isInGroup = Thread.IsGroup;
            var fresh = await Task.Run(async () =>
                MmsStore.ReadOne(Platform.AppContext, MmsRowId.ToStore(newId)) is { } row
                    ? await ToChatMessageAsync(row, isInGroup, DateTime.Now, CultureInfo.CurrentUICulture, CancellationToken.None)
                    : null);

            // Two changes can be read at once: a row that is not there any more has been replaced already.
            var index = Messages.ToList().FindIndex(m => m.Id == oldId);
            if (fresh is null || Thread.ThreadId != threadId || index < 0)
                return;

            var old = Messages[index];
            fresh.IsStarred = old.IsStarred;
            fresh.ReactionEmoji = old.ReactionEmoji;
            fresh.IsUnread = old.IsUnread;
            fresh.IsLastMessage = old.IsLastMessage;
            fresh.IsSelectionMode = old.IsSelectionMode;
            fresh.IsSelected = old.IsSelected;
            fresh.SearchMark = Search.MarkFor(fresh.Id);

            InPlace(() =>
            {
                // A message that arrived in between may have brought the new row in with it, at the end.
                if (newId != oldId && Messages.FirstOrDefault(m => m.Id == newId) is { } early)
                {
                    Items.Remove(early);
                    Messages.Remove(early);
                    RemoveEmptyDaySeparators();
                    ShiftLoadedCount(-1);
                }

                Items[Items.IndexOf(old)] = fresh;
                Messages[Messages.IndexOf(old)] = fresh;
                old.ReplacedBy = fresh;
            });
        }
        catch (Exception ex)
        {
            // Opening the chat again shows it.
            System.Diagnostics.Debug.WriteLine($"Replacing a row failed: {ex.GetType().Name}");
        }
    }

    private void InPlace(Action change)
    {
        if (RowDispatcher is not null)
            RowDispatcher(change);
        else
            change();
    }

    private async Task RefreshNewestAsync()
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }

        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                var thread = Thread;
                if (thread.ThreadId <= 0)
                    return;

                // Building the page (links, dates, rows) must not run on the UI thread, where this was called from.
                var changes = _rowChanges;
                var data = await Task.Run(() => FetchMessagesAsync(thread, RecentPageSize));
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    // Read while a row was replaced, it can still hold the old one, which would come in as a new message.
                    if (changes != _rowChanges)
                        _refreshAgain = true;
                    else
                        AppendNew(thread.ThreadId, data);
                });
            }
            while (_refreshAgain);
        }
        catch (Exception)
        {
            // Best effort: the next incoming message or reopening the chat catches up.
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void AppendNew(long threadId, PreparedChatData data)
    {
        // Another chat was opened while this was being read, or the first page is still loading. A chat whose first page
        // was empty (a new conversation) is loaded all the same and takes the row.
        if (Thread.ThreadId != threadId || !_firstPageApplied)
            return;

        var known = new Dictionary<long, ChatMessage>();
        foreach (var existing in Messages)
        {
            if (existing.Id > 0)
                known[existing.Id] = existing;
        }

        // A send whose row is not stored yet (Id 0) would show up here as a "new" outgoing message.
        // A held message has no row yet either, but nothing is being stored for it, so it does not hide other rows.
        var sendInFlight = Messages.Any(m => m.Id == 0 && m.IsOutgoing && !m.IsHeld);

        var appended = 0;
        var seen = ChatPresence.IsAppVisible || ChatPresence.IsThreadInWindow(threadId);
        ChatMessage? lastIncoming = null;

        foreach (var fetched in data.Messages)
        {
            if (known.TryGetValue(fetched.Id, out var current))
            {
                if (current.ReactionEmoji != fetched.ReactionEmoji && !current.IsReactionSending)
                    current.ReactionEmoji = fetched.ReactionEmoji;
                continue;
            }

            if (sendInFlight && fetched.IsOutgoing)
                continue;

            if (fetched.IsOutgoing)
                RemoveLeaving();

            // Read when the chat is on screen. With the app in the background (another app opened over it) the message
            // stays unread, or its notification would be dismissed before it was ever seen.
            fetched.IsUnread = !seen && fetched.IsUnread;
            AppendMessage(fetched);
            appended++;
            if (!fetched.IsOutgoing)
                lastIncoming = fetched;
        }

        if (appended == 0)
            return;

        if (lastIncoming != null)
        {
            foreach (var message in Messages)
                message.IsLastMessage = false;
            lastIncoming.IsLastMessage = true;
        }

        ShiftLoadedCount(appended);
        EvictCache(threadId);
        MessagesAppended?.Invoke();
        if (seen)
            _ = _smsService.MarkThreadAsReadAsync(threadId);
    }

    /// <summary>The app is back on screen: what arrived while it was away is seen now.</summary>
    public static void MarkActiveThreadSeen()
    {
        // The small window may have sent or changed the draft that was saved when the app was left.
        if (_active is { _drafts: not null, Thread.ThreadId: > 0 } chat)
        {
            chat.RemoveLeaving();
            chat.RestoreDraft();
        }

        _active?.MarkThreadSeen();
    }

    public void MarkThreadSeen()
    {
        if (Thread.ThreadId <= 0)
            return;

        foreach (var message in Messages)
            message.IsUnread = false;
        _ = _smsService.MarkThreadAsReadAsync(Thread.ThreadId);
    }

    // Adds a message at the bottom, under a new day header when it is the first message of its day.
    // Decided against the last message on screen, not the fetched page: a sent bubble is shown before
    // its row is stored, so the page cannot tell which days the list already has a header for.
    private void AppendMessage(ChatMessage message)
    {
        var previous = Messages.Count > 0 ? Messages[^1] : null;
        if (previous is null || previous.Timestamp.Date != message.Timestamp.Date)
        {
            var text = _dateFormatter.FormatDateSeparator(message.Timestamp, DateTime.Now, CultureInfo.CurrentUICulture);
            Items.Add(new DateSeparatorItem(text));
        }

        Items.Add(message);
        Messages.Add(message);
    }

    private void MarkSenders()
    {
        if (!Thread.IsGroup)
            return;

        string? before = null;
        foreach (var message in Messages)
        {
            message.ShowsSender = GroupConversation.StartsRun(before, message.Sender);
            before = message.Sender;
        }
    }

    // A day whose messages were all deleted keeps no header.
    private void RemoveEmptyDaySeparators()
    {
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i] is DateSeparatorItem && (i == Items.Count - 1 || Items[i + 1] is DateSeparatorItem))
                Items.RemoveAt(i);
        }
    }

    // _loadedCount is how many rows from the newest are in the list, which search jumps rely on. Paging itself goes
    // by _oldest, which rows stored or deleted above it don't move, so a page fetched ahead stays valid.
    private void ShiftLoadedCount(int delta) => _loadedCount = Math.Max(0, _loadedCount + delta);

    private bool _isSelectionMode;
    public bool IsSelectionMode
    {
        get => _isSelectionMode;
        set
        {
            if (SetField(ref _isSelectionMode, value))
            {
                OnPropertyChanged(nameof(IsNotSelectionMode));
                OnPropertyChanged(nameof(IsInputBarVisible));
                foreach (var msg in Messages)
                {
                    msg.IsSelectionMode = value;
                    if (!value)
                        msg.IsSelected = false;
                }
                UpdateSelectedCount();
            }
        }
    }

    public bool IsNotSelectionMode => !IsSelectionMode;

    // The message box makes no sense while picking messages or while the search bar and its keyboard are up.
    public bool IsInputBarVisible => !IsSelectionMode && !Search.IsActive;

    private int _selectedCount;
    public int SelectedCount
    {
        get => _selectedCount;
        private set
        {
            if (SetField(ref _selectedCount, value))
            {
                OnPropertyChanged(nameof(SelectedCountText));
                OnPropertyChanged(nameof(HasSelectedMessages));
            }
        }
    }

    public bool HasSelectedMessages => _selectedCount > 0;

    public string SelectedCountText
    {
        get
        {
            var loc = Localization.LocalizationManager.Instance;
            return string.Format(loc["Chat_SelectedCount"], _selectedCount);
        }
    }

    public void EnterSelectionMode(ChatMessage initialMessage)
    {
        // Selecting is for acting on stored rows; a held message has none.
        if (initialMessage.IsHeld)
            return;

        IsSelectionMode = true;
        initialMessage.Current.IsSelected = true;
        UpdateSelectedCount();
    }

    public void ExitSelectionMode()
    {
        IsSelectionMode = false;
    }

    public void ToggleMessageSelection(ChatMessage message)
    {
        if (!IsSelectionMode || message.IsHeld)
            return;

        message.IsSelected = !message.IsSelected;
        UpdateSelectedCount();

        if (_selectedCount == 0)
        {
            ExitSelectionMode();
        }
    }

    public void SelectAllMessages()
    {
        foreach (var msg in Messages)
            msg.IsSelected = !msg.IsHeld;
        UpdateSelectedCount();
    }

    public void UpdateSelectedCount()
    {
        SelectedCount = Messages.Count(m => m.IsSelected);
    }

    public async Task ToggleStarAsync(ChatMessage message)
    {
        message = message.Current;
        var newState = !message.IsStarred;
        message.IsStarred = newState;
        await _metadataRepo.SetStarredAsync(message.Id, Thread.ThreadId, newState);
    }

    public async Task StarSelectedMessagesAsync()
    {
        var selected = Messages.Where(m => m.IsSelected).ToList();
        var allStarred = selected.All(m => m.IsStarred);
        var targetState = !allStarred;

        foreach (var msg in selected.Select(m => m.Current))
        {
            msg.IsStarred = targetState;
            await _metadataRepo.SetStarredAsync(msg.Id, Thread.ThreadId, targetState);
        }
    }

    public async Task SetReactionAsync(ChatMessage message, string emoji)
    {
        // A reaction quotes the message in an SMS. What came as MMS stays there, and a group gets no SMS.
        if (message.IsOutgoing || message.Mms is not null || Thread.IsGroup)
            return;
        // Fail fast on unmapped emoji (the dock only offers the 6 mapped ones):
        // don't touch local state at all.
        if (ReactionHelper.MapEmojiToVerb(emoji) is null)
            return;

        // A sent reaction is an SMS and cannot be taken back: choosing the same one again does nothing, except
        // sending it again when the first attempt failed.
        if (message.ReactionEmoji == emoji)
        {
            if (message.HasReactionFailed)
                await RetryReactionAsync(message);
            return;
        }

        var newEmoji = emoji;
        message.ReactionEmoji = newEmoji;

        await _metadataRepo.SetReactionAsync(message.Id, Thread.ThreadId, newEmoji, fromMe: true);

        message.IsReactionSending = true;
        message.HasReactionFailed = false;

        // Always the iPhone-compatible English template (verbs + curly quotes):
        // no other SMS app recognizes any other template.
        var reactionText = ReactionHelper.FormatReactionSms(newEmoji, message.Body);

        var targetSubId = ResolveSubId(message.SubId);
        var address = SendAddress;

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _smsService.SendSmsAsync(address, reactionText, targetSubId);
                ShiftLoadedCount(1);
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    message.IsReactionSending = false;
                    message.HasReactionFailed = result == SmsSendResult.Failed;
                });
            }
            catch
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    message.IsReactionSending = false;
                    message.HasReactionFailed = true;
                });
            }
        });
    }

    public async Task RetryReactionAsync(ChatMessage message)
    {
        if (string.IsNullOrEmpty(message.ReactionEmoji) || message.Mms is not null || Thread.IsGroup)
            return;

        string reactionText;
        try
        {
            reactionText = ReactionHelper.FormatReactionSms(message.ReactionEmoji, message.Body);
        }
        catch (ArgumentException)
        {
            // Stale unmapped emoji from before the dock was restricted: mark failed
            // and bail instead of throwing on a background tap handler.
            message.IsReactionSending = false;
            message.HasReactionFailed = true;
            return;
        }

        message.HasReactionFailed = false;
        message.IsReactionSending = true;

        var targetSubId = ResolveSubId(message.SubId);
        var address = SendAddress;

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _smsService.SendSmsAsync(address, reactionText, targetSubId);
                ShiftLoadedCount(1);
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    message.IsReactionSending = false;
                    message.HasReactionFailed = result == SmsSendResult.Failed;
                });
            }
            catch
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    message.IsReactionSending = false;
                    message.HasReactionFailed = true;
                });
            }
        });
    }

    public async Task<bool> DeleteMessageAsync(ChatMessage message)
    {
        var success = await _smsService.DeleteMessagesAsync([message.Current.Id]);
        // Asked for once more: a download can also end while the store is at work.
        message = message.Current;
        if (success)
        {
            Items.Remove(message);
            Messages.Remove(message);
            RemoveEmptyDaySeparators();
            ShiftLoadedCount(-1);
            EvictCache(Thread.ThreadId);
            return true;
        }

        return await ReconcileAfterFailedDeleteAsync([message]);
    }

    /// <summary>
    /// A delete that removed nothing usually means the rows were already gone (the chat showed an old page). The chat is
    /// read again from the provider, the rows that no longer exist leave the list, and the result says whether every
    /// message asked for is gone. False means some still exist and could not be deleted.
    /// </summary>
    private async Task<bool> ReconcileAfterFailedDeleteAsync(IReadOnlyCollection<ChatMessage> attempted)
    {
        var thread = Thread;
        EvictCache(thread.ThreadId);
        try
        {
            var data = await Task.Run(() => FetchMessagesAsync(thread, Math.Max(_loadedCount, RecentPageSize)));
            var present = data.Messages.Where(m => m.Id > 0).Select(m => m.Id).ToHashSet();

            return await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (Thread.ThreadId != thread.ThreadId)
                    return true;

                var gone = Messages.Where(m => m.Id > 0 && !present.Contains(m.Id)).ToList();
                foreach (var msg in gone)
                {
                    Items.Remove(msg);
                    Messages.Remove(msg);
                }

                if (gone.Count > 0)
                {
                    RemoveEmptyDaySeparators();
                    ShiftLoadedCount(-gone.Count);
                }

                var failed = attempted.Any(m => present.Contains(m.Current.Id));
                if (!failed)
                    ExitSelectionMode();
                return !failed;
            });
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<bool> DeleteSelectedMessagesAsync()
    {
        var selected = Messages.Where(m => m.IsSelected).ToList();
        if (selected.Count == 0)
            return false;

        var ids = selected.Select(m => m.Id).ToList();
        var success = await _smsService.DeleteMessagesAsync(ids);
        if (success)
        {
            foreach (var msg in selected.Select(m => m.Current))
            {
                Items.Remove(msg);
                Messages.Remove(msg);
            }
            RemoveEmptyDaySeparators();
            ExitSelectionMode();
            ShiftLoadedCount(-selected.Count);
            EvictCache(Thread.ThreadId);
            return true;
        }

        return await ReconcileAfterFailedDeleteAsync(selected);
    }

    public string GetSelectedMessagesText() => string.Join(Environment.NewLine, GetSelectedMessageBodies());

    public List<string> GetSelectedMessageBodies() =>
        Messages.Where(m => m.IsSelected && m.Body.Length > 0).OrderBy(m => m.Timestamp).Select(m => m.Body).ToList();

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
