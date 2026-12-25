using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gheychi.App.Gestures;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.Services;
using Gheychi.App.Ui;
using Gheychi.App.ViewModels;
using Gheychi.Core.Notifications;
using Gheychi.Core.Services;
using Gheychi.App.Theming;

namespace Gheychi.App.Controls;

/// <summary>Where a message bubble was on screen when it was held, in dips from the top of the chat.</summary>
public sealed record MessageBounds(double Y, double Height, double Width = 0);

public partial class ChatView : UserControl
{
    private const int OlderTriggerAhead = 40;

    internal static readonly TimeSpan CodeCopiedShown = TimeSpan.FromMilliseconds(2200);
    private static readonly TimeSpan ButtonFade = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan OverlayOpen = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan OverlayClose = TimeSpan.FromMilliseconds(150);

    // True while the newest message is on screen; decides if an arriving message is followed or
    // only announced by the scroll-to-bottom button.
    private bool _followTail = true;
    private ChatViewModel? _liveVm;
    private bool _initialLayoutSettled;
    private bool _buttonVisible;
    private bool _counterOn;
    private int _counterParts = -1;
    private int _counterRemaining;
    private bool _composerUpdateQueued;
    private bool _loadingOlder;
    private bool _stickPending;
    private bool _stickyPending;
    private bool _holdFired;
    private bool _closing;
    private IPointer? _pressPointer;
    private Point _pressPoint;
    private bool _pressMoved;
    private bool _pressInBackEdge;
    private bool _stoppedFling;
    private bool _initialPending;
    private int? _initialUnread;
    private long _lastOffsetChangeTick;
    private int _lastFirstVisibleIndex = -1;
    private long _lastDateUpdateTime;
    private double _targetAnchorX;
    private Geometry? _starIcon;
    private Geometry? _starFillIcon;
    // ElevatedBubbleBorder's own Padding and BorderThickness in the markup, put back after a big emoji took them off.
    private static readonly Thickness BubblePadding = new(10, 7);
    private static readonly Thickness BubbleRingThickness = new(1.5);
    private IBrush? _bubbleRing;
    private BoxShadows? _bubbleShadow;

    private readonly IBlockedSenders? _blocked;
    private readonly IThreadSettings? _threadSettings;
    private ChatMessage? _targetMessage;

    // Where the list was when a message was held: the actions of the menu change rows, and the list has to stay where it is.
    private ScrollAnchor[]? _heldAnchors;

    internal ChatViewModel? Vm => DataContext as ChatViewModel;

    public ChatView()
    {
        InitializeComponent();
        // Room for two lines more than the box had at the default text size, whatever the size is.
        MessageEntry.MaxHeight += 2 * Gheychi.App.Theming.TextScale.Body * 1.4;

        var initialVm = new ChatViewModel();
        initialVm.SafeDispatcher = SafePrependItems;
        initialVm.RowDispatcher = ChangeRow;
        DataContext = initialVm;

        _blocked = IPlatformApplication.Current?.Services.GetService<IBlockedSenders>();
        if (_blocked is not null)
            _blocked.Changed += (_, _) => MainThread.BeginInvokeOnMainThread(RefreshBlocked);
        _threadSettings = IPlatformApplication.Current?.Services.GetService<IThreadSettings>();
        PreferencesThreadSettings.SnoozeChanged += id => MainThread.BeginInvokeOnMainThread(() => RefreshHeaderMute(id));

        SimDigit.RenderTransform = new TranslateTransform(0, AppFonts.BadgeDigitOffsetY + 1.4);
        TextInputOptions.SetReturnKeyType(SearchEntry, TextInputReturnKeyType.Search);
        // Without these the keyboard's enter key is a tick that closes it, instead of a new line.
        TextInputOptions.SetMultiline(MessageEntry, true);
        TextInputOptions.SetReturnKeyType(MessageEntry, TextInputReturnKeyType.Return);

        // One handler per gesture for the whole list: a row has no handlers of its own.
        MessagesList.Scrolled += OnMessagesScrolled;
        MessagesList.AddHandler(PointerPressedEvent, OnMessagePressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        MessagesList.AddHandler(PointerMovedEvent, OnMessagePointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        MessagesList.AddHandler(PointerCaptureLostEvent, OnMessagePointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        MessagesList.AddHandler(TappedEvent, OnMessageTapped);
        MessagesList.AddHandler(HoldingEvent, OnMessageHolding);
        InitTextSelection();
        InitEmoji();
        InitAttach();

        // A touch released on a button that cannot take focus hands focus to the nearest parent that can, PageContent,
        // and the keyboard closes with the box. Handled before it reaches the send or SIM button, the release gives no
        // focus away; it still taps, since gestures do not look at Handled.
        Composer.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.Source is Visual source && source.GetSelfAndVisualAncestors().Any(v => v == SendButton || v == SimButton || v == AttachButton))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);

        // The soft keyboard resizes the page: keep insets in sync and keep the newest message in view when focused.
        MessageEntry.GotFocus += (_, _) =>
        {
            MainView.Current?.RefreshKeyboardInsets();
            ScrollToEnd();
        };
        MessageEntry.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty || _composerUpdateQueued)
                return;

            // Many keyboards retype the word being typed on every key: Avalonia deletes it, then inserts the new one,
            // so Text is briefly shorter (empty while on the first word). Acting on that would close and reopen the
            // send button, and its forced layout would let the box drop a line and the list jump. Act once, after the key.
            _composerUpdateQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _composerUpdateQueued = false;
                UpdateSendButton();
                UpdateCounter();
            }, DispatcherPriority.Normal);
        };
    }

    public event Func<Task>? BackRequested;

    public bool IsChatOpen => true;

    public bool SuppressAutoScroll { get; set; }

    /// <summary>
    /// Resets the chat for <paramref name="thread"/> before it slides in and returns its cached first page, if any.
    /// Nothing is bound to the list here: filling it is the slow part of opening a chat, and doing it before or
    /// during the slide (which runs on the UI thread) held the slide back. The caller applies the page after.
    /// </summary>
    public PreparedChatData? PrepareForTransition(ThreadItem thread)
    {
        var cached = PrepareForTransitionCore(thread);
        AttachLiveUpdates();
        return cached;
    }

    private void AttachLiveUpdates()
    {
        if (Vm is null)
            return;

        if (!ReferenceEquals(_liveVm, Vm))
        {
            DetachLiveUpdates();
            _liveVm = Vm;
            _liveVm.MessagesAppended += OnMessagesAppended;
            _liveVm.AttachmentsChanged += UpdateAttachments;
            _liveVm.Pending.Attach();
        }

        _liveVm.StartLiveUpdates();
        UpdateAttachments();
    }

    private void DetachLiveUpdates()
    {
        if (_liveVm is null)
            return;

        _liveVm.MessagesAppended -= OnMessagesAppended;
        _liveVm.AttachmentsChanged -= UpdateAttachments;
        _liveVm.Pending.Detach();
        _liveVm.StopLiveUpdates();
        _liveVm = null;
    }

    private void OnMessagesAppended()
    {
        if (_followTail)
            ScrollToEnd();
        else
            ShowScrollToBottomButton();
    }

    // The view model stays when the conversation changes: whoever waited for something asks this before going on.
    private bool IsStillOpen(long threadId) => !_closing && Vm?.Thread.ThreadId == threadId;

    private PreparedChatData? PrepareForTransitionCore(ThreadItem thread)
    {
        _closing = false;
        _pressPointer = null;
        _pressMoved = false;
        _pressInBackEdge = false;
        LoadCounterSetting();
        CloseTextSelection();
        _followTail = true;
        _initialLayoutSettled = false;
        _initialPending = false;
        _lastFirstVisibleIndex = -1;
        _loadingOlder = false;
        HideScrollToBottomButton();
        CloseAttachPanel(slide: false);

        if (Vm is not { } vm)
        {
            vm = new ChatViewModel { RowDispatcher = ChangeRow };
            DataContext = vm;
        }

        vm.ResetForOpen();
        vm.Thread = thread;
        RefreshBlocked();
        RefreshHeaderMute(thread.ThreadId);
        ApplyWallpaper(thread.ThreadId);
        vm.SafeDispatcher = SafePrependItems;
        vm.Items.Clear();
        vm.Messages.Clear();
        vm.StickyDate = string.Empty;
        ShowSkeleton();

        return ChatViewModel.TryGetCached(thread.ThreadId, out var cached) ? cached : null;
    }

    /// <summary>Reads the first page off the UI thread; call from the UI thread.</summary>
    public Task<PreparedChatData?> FetchMessagesAsync(ThreadItem thread, CancellationToken ct = default, int unreadHint = 0)
    {
        if (Vm is not { } vm)
            return Task.FromResult<PreparedChatData?>(null);

        return Task.Run<PreparedChatData?>(async () =>
            await vm.FetchMessagesAsync(thread, cancellationToken: ct, unreadHint: unreadHint));
    }

    public void ApplyMessages(PreparedChatData data)
    {
        HideSkeleton();
        if (Vm is null)
            return;

        Vm.SafeDispatcher = SafePrependItems;
        Vm.ApplyMessages(data, data.RawCount);

        ScrollToInitialPosition(data.FirstUnreadIndex);
    }

    public void Bind(ThreadItem thread)
    {
        if (PrepareForTransition(thread) is { } cached)
        {
            ApplyMessages(cached);
            return;
        }

        if (Vm is not null)
        {
            _ = Vm.LoadMessagesAsync(thread).ContinueWith(_ =>
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    HideSkeleton();
                    ScrollToBottom();
                });
            });
        }
    }

    public void Bind(ChatViewModel vm)
    {
        LoadCounterSetting();
        _initialLayoutSettled = false;
        _lastFirstVisibleIndex = -1;
        vm.SafeDispatcher = SafePrependItems;
        vm.RowDispatcher = ChangeRow;
        HideSkeleton();
        HideScrollToBottomButton();
        DataContext = vm;
        RefreshBlocked();
        RefreshHeaderMute(vm.Thread.ThreadId);
        ApplyWallpaper(vm.Thread.ThreadId);
    }

    private void ApplyWallpaper(long threadId)
    {
        var wallpaper = ChatWallpapers.For(threadId);
        var photo = wallpaper.Kind == WallpaperKind.File ? WallpaperFiles.Load(wallpaper.Id) : null;
        // A photo that cannot be read falls back to the default, then to none.
        if (wallpaper.Kind == WallpaperKind.File && photo is null)
        {
            wallpaper = ChatWallpaper.Effective(string.Empty, AppPreferences.ChatWallpaper);
            photo = wallpaper.Kind == WallpaperKind.File ? WallpaperFiles.Load(wallpaper.Id) : null;
        }

        var fill = wallpaper.Kind == WallpaperKind.Preset ? WallpaperPresets.Brush(wallpaper.Id) : null;
        WallpaperFill.Background = fill;
        WallpaperFill.IsVisible = fill is not null;
        WallpaperImage.Source = photo;
        WallpaperImage.IsVisible = photo is not null;
        WallpaperScrim.IsVisible = photo is not null && ThemeState.IsDark;
    }

    private void OnWallpaperChanged(long threadId)
    {
        if (Vm is { } vm && (threadId == 0 || threadId == vm.Thread.ThreadId))
            ApplyWallpaper(vm.Thread.ThreadId);
    }

    private void RefreshHeaderMute(long threadId)
    {
        if (Vm is not { } vm || vm.Thread.ThreadId != threadId)
            return;

        var muted = MuteDialogs.IsMuted(_threadSettings, threadId);
        vm.Thread.IsMuted = muted;
        HeaderMutedIcon.IsVisible = muted;
    }

    private void RefreshBlocked()
    {
        var blocked = _blocked is not null && Vm?.Thread.Phone is { Length: > 0 } phone && _blocked.IsBlocked(phone);
        var noReply = !blocked && Vm is { CanReply: false };
        BlockedBar.IsVisible = blocked;
        NoReplyBar.IsVisible = noReply;
        Composer.IsVisible = !blocked && !noReply;
        if (!Composer.IsVisible)
            CloseAttachPanel();
    }

    // The whole pill is the input, not only the line of text in it.
    private void OnInputBarTapped(object? sender, TappedEventArgs e)
    {
        if (_attachOpen)
            CloseAttachPanel(showKeyboard: true);
        else
            MessageEntry.Focus();
    }

    // The send button is there while there is something to send, and grows in when the first character is typed.
    private void UpdateSendButton()
    {
        var show = !string.IsNullOrWhiteSpace(MessageEntry.Text) || Vm?.Attachments.HasItems == true;
        if (show == SendButton.IsVisible)
            return;

        SendButton.IsVisible = show;
        AttachButton.IsVisible = !show;
        if (!show)
            return;

        SendButton.UpdateLayout();
        _ = OverlayAnimator.FadeAsync(SendButton, 0, 1, ButtonFade);
        _ = ScaleAsync(SendButton, 0.6, 1.0, ButtonFade, 0.5);
    }

    // The setting is read when a chat opens, not on every key.
    private void LoadCounterSetting()
    {
        _counterOn = Gheychi.App.Services.AppPreferences.ShowCharCounter;
        UpdateCounter();
    }

    // "52 / 2": characters left in the current part, then the number of parts. Hidden while the send button is, and where no SMS goes.
    private void UpdateCounter()
    {
        var text = MessageEntry.Text;
        if (!_counterOn || string.IsNullOrWhiteSpace(text) || Vm?.Attachments.HasItems == true || Vm?.Thread.IsGroup == true)
        {
            SegmentCounter.IsVisible = false;
            _counterParts = -1;
            return;
        }

        var segments = SmsSegmentCounter.Count(text);
        if (segments.Parts == _counterParts && segments.Remaining == _counterRemaining)
            return;

        _counterParts = segments.Parts;
        _counterRemaining = segments.Remaining;
        SegmentCounter.Text = $"{segments.Remaining} / {segments.Parts}";
        SegmentCounter.IsVisible = true;
    }

    private void OnUnblockTapped(object? sender, TappedEventArgs e)
    {
        if (_blocked is null || Vm?.Thread.Phone is not { Length: > 0 } phone)
            return;

        _blocked.SetBlocked(phone, false);
        Toast.Show(LocalizationManager.Instance["Profile_Unblocked"]);
        RefreshBlocked();
    }

    public void ScrollToBottom() => ScrollToEnd();

    public Task Open(ChatViewModel vm)
    {
        Bind(vm);
        return Task.CompletedTask;
    }

    public Task Close()
    {
        _closing = true;
        _pressPointer = null;
        _pressMoved = true;
        // Asked about this conversation, and another one may come in its place.
        Sheet.DismissAll();
        MenuMotion.Hide(HeaderMenuOverlay);
        LinkPopup.Hide();
        CloseSearch();
        Vm?.ExitSelectionMode();
        DetachLiveUpdates();
        HideSkeleton();
        DropSelection(MessageEntry);
        DropSelection(SearchEntry);
        CloseEmojiPanel();
        ReleaseInputFocus();
        return Task.CompletedTask;
    }

    // The selection handles live in a layer above the page and are only removed when the box loses focus with its
    // menu closed; a box that lost focus while its menu was open would leave them on screen after the chat is gone.
    private void DropSelection(TextBox box)
    {
        var menuOpen = TextMenu.IsOpen(box);
        TextMenu.Close(box);
        if (!menuOpen && box.SelectionStart == box.SelectionEnd)
            return;

        box.ClearSelection();
        if (!box.IsFocused)
            box.Focus();
        PageContent.Focus();
    }

    /// <summary>Puts the cursor in the message box (and brings up the keyboard).</summary>
    public void FocusMessageInput() => MessageEntry.Focus();

    /// <summary>Takes the keyboard down, e.g. before another page covers the chat.</summary>
    public void ReleaseInputFocus()
    {
        if (MessageEntry.IsFocused || SearchEntry.IsFocused)
            PageContent.Focus();
    }

    /// <summary>Called once the overlay is out of sight: no popup or selection state of this chat may still show when it opens again.</summary>
    public void ResetAfterClose()
    {
        SelectionOverlay.IsVisible = false;
        MessageInfoModal.IsVisible = false;
        MenuMotion.Hide(HeaderMenuOverlay);
        LinkPopup.Hide();
        CloseEmojiPanel();
        CloseAttachPanel(slide: false);
        Vm?.ExitSelectionMode();
    }

    // ---- Scrolling ----------------------------------------------------------------------------

    /// <summary>Opens at the first unread message when there is one, otherwise at the newest.</summary>
    public void ScrollToInitialPosition(int? firstUnreadIndex)
    {
        if (Vm is null || Vm.Items.Count == 0)
        {
            _initialLayoutSettled = true;
            HideScrollToBottomButton();
            return;
        }

        var count = Vm.Items.Count;
        var isUnread = firstUnreadIndex is >= 0 && firstUnreadIndex.Value < count;
        if (isUnread)
        {
            _followTail = false;
            MessagesList.ScrollToIndex(firstUnreadIndex!.Value, RowAlignment.Start);
        }
        else
        {
            ScrollToEnd();
        }

        if (!isUnread || firstUnreadIndex!.Value >= count - 2)
            HideScrollToBottomButton();

        // A chat shown the moment its messages arrive (a tapped notification opens it without a slide) has had no layout
        // yet, and a row cannot be scrolled to before it exists: the position is taken again when the first layout is done.
        _initialPending = !MessagesList.IsLaidOut;
        _initialUnread = firstUnreadIndex;

        // Anchoring at the target has to be done before history pagination is allowed: it moves the first row.
        Dispatcher.UIThread.Post(() =>
        {
            _initialLayoutSettled = true;
            UpdateScrollButtonVisibility();
        }, DispatcherPriority.Background);
    }

    private void ScrollToEnd()
    {
        if (SuppressAutoScroll || Vm is null || Vm.Items.Count == 0)
            return;

        MessagesList.ScrollToEnd();
        _followTail = true;
        HideScrollToBottomButton();
    }

    /// <summary>
    /// Runs a change that prepends rows (a history page) and keeps the reader's place: the panel keeps its offset
    /// when rows are inserted above it, which would jump the list, so the rows on screen are put back afterwards.
    /// </summary>
    public void SafePrependItems(Action action)
    {
        var anchors = MessagesList.CaptureAnchors();
        action();
        if (anchors.Length > 0)
            MessagesList.RestoreAnchor(anchors);

        _lastFirstVisibleIndex = -1;
    }

    // A photo that takes the place of its announcement is taller: at the end of the chat the end stays in view.
    private void ChangeRow(Action change)
    {
        var atEnd = _followTail && MessagesList.IsAtBottom;
        SafePrependItems(change);
        if (atEnd)
            ScrollToEnd();
    }

    private void OnScrollToBottomTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null || Vm.Items.Count == 0)
            return;

        HideScrollToBottomButton();
        MessagesList.StopFling();
        ScrollToEnd();
    }

    private void UpdateScrollButtonVisibility()
    {
        if (Vm is null || Vm.Items.Count == 0 || MessagesList.IsAtBottom)
            HideScrollToBottomButton();
        else
            ShowScrollToBottomButton();
    }

    private void ShowScrollToBottomButton()
    {
        if (_buttonVisible)
            return;

        _buttonVisible = true;
        ScrollToBottomButton.IsVisible = true;
        _ = OverlayAnimator.FadeAsync(ScrollToBottomButton, 0, 1, ButtonFade);
    }

    private void HideScrollToBottomButton()
    {
        if (!_buttonVisible)
            return;

        _buttonVisible = false;
        _ = HideScrollToBottomButtonAsync();
    }

    private async Task HideScrollToBottomButtonAsync()
    {
        await OverlayAnimator.FadeAsync(ScrollToBottomButton, 1, 0, ButtonFade);
        if (_buttonVisible)
            ScrollToBottomButton.Opacity = 1;
        else
            ScrollToBottomButton.IsVisible = false;
    }

    private void OnMessagesScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta.Y != 0)
        {
            _lastOffsetChangeTick = Environment.TickCount64;
            // The bar would stay where the text was; the selection moves along (a hold on it brings the bar back).
            if (IsTextSelected)
                TextMenu.Close(SelectionBox);
        }

        if (Vm is not { } vm || vm.Items.Count == 0)
            return;

        if (_initialPending && MessagesList.IsLaidOut)
        {
            _initialPending = false;
            var unread = _initialUnread;
            Dispatcher.UIThread.Post(() => ScrollToInitialPosition(unread));
            return;
        }

        // Android lays the app out at 1x1 px while its surface is gone (minimized, screen off). A list with no room for
        // a row says nothing about where the reader is: it dropped the tail, showed the button, dated the pill by the
        // first row and paged in the whole history, and the chat came back blank (#59).
        if (MessagesList.Scroll is { } scroll && scroll.Viewport.Height <= scroll.Padding.Bottom)
            return;

        // The page got shorter or taller (the keyboard): stay on the newest message.
        if (e.ViewportDelta.Y != 0 && _followTail)
            StickToBottomSoon();

        var first = MessagesList.FirstVisibleIndex;
        var last = MessagesList.LastVisibleIndex;
        if (last >= vm.Items.Count - 2 || MessagesList.IsAtBottom)
        {
            _followTail = true;
            HideScrollToBottomButton();
        }
        else if (last >= 0)
        {
            _followTail = false;
            ShowScrollToBottomButton();
        }

        if (first < 0 || first == _lastFirstVisibleIndex)
            return;

        var oldFirst = _lastFirstVisibleIndex;
        _lastFirstVisibleIndex = first;

        // Throttle sticky date updates to at most once per 180ms during fast scrolling; the last position still gets its label.
        var now = Environment.TickCount64;
        if (now - _lastDateUpdateTime > 180)
        {
            _lastDateUpdateTime = now;
            UpdateStickyDate();
        }
        else if (!_stickyPending)
        {
            _stickyPending = true;
            DispatcherTimer.RunOnce(() =>
            {
                _stickyPending = false;
                _lastDateUpdateTime = Environment.TickCount64;
                UpdateStickyDate();
            }, TimeSpan.FromMilliseconds(180));
        }

        // Never on open: the first layout moves the first row. Only while the reader moves up toward older rows.
        if (_initialLayoutSettled && oldFirst >= 0 && first < oldFirst && first <= OlderTriggerAhead && vm.HasMore)
            TriggerLoadOlder();
    }

    private void UpdateStickyDate()
    {
        if (Vm is not { } vm || _lastFirstVisibleIndex < 0)
            return;

        var day = vm.GetDateForIndex(_lastFirstVisibleIndex);
        if (!string.IsNullOrEmpty(day) && day != vm.StickyDate)
            vm.StickyDate = day;
    }

    // Layout is still running when the scroll event arrives: scrolling right then would re-enter it.
    private void StickToBottomSoon()
    {
        if (_stickPending)
            return;

        _stickPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _stickPending = false;
            if (_followTail && !IsSearching)
                ScrollToEnd();
        });
    }

    private void TriggerLoadOlder()
    {
        if (Vm is not { } vm || _loadingOlder || !_initialLayoutSettled)
            return;

        _loadingOlder = true;
        var threadId = vm.Thread.ThreadId;

        // Posted, never started from the scroll event: the load may complete at once and change the list mid-layout.
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            var loaded = false;
            try
            {
                loaded = await vm.LoadOlderAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Loading older messages failed: {ex}");
            }
            finally
            {
                _loadingOlder = false;
            }

            // A fling that outran the page ended at the top, where no scroll event follows to ask for the next one.
            if (loaded && _initialLayoutSettled && vm.HasMore && IsStillOpen(threadId) && MessagesList.FirstVisibleIndex is >= 0 and <= OlderTriggerAhead)
                TriggerLoadOlder();
        });
    }

    // ---- Skeleton -----------------------------------------------------------------------------

    public void ShowSkeleton()
    {
        SkeletonOverlay.IsVisible = true;
        SkeletonOverlay.Opacity = 1;
        StartSkeletonPulse();
    }

    public void HideSkeleton()
    {
        StopSkeletonPulse();
        SkeletonOverlay.IsVisible = false;
    }

    // A compositor animation: nothing runs in managed code per frame while the chat opens.
    private void StartSkeletonPulse()
    {
        if (ElementComposition.GetElementVisual(SkeletonOverlay) is not { } visual)
            return;

        var easing = new SineEaseInOut();
        var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        pulse.Target = "Opacity";
        pulse.InsertKeyFrame(0f, 1f, easing);
        pulse.InsertKeyFrame(1f, 0.35f, easing);
        pulse.Duration = TimeSpan.FromMilliseconds(550);
        pulse.Direction = PlaybackDirection.Alternate;
        pulse.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", pulse);
    }

    private void StopSkeletonPulse()
    {
        if (ElementComposition.GetElementVisual(SkeletonOverlay) is not { } visual)
            return;

        visual.StopAnimation("Opacity");
        visual.Opacity = 1f;
    }

    // ---- Gestures on the list -----------------------------------------------------------------

    // A finger that lands on a list that is still moving stops it: that touch is not a tap or a hold on the row under it.
    private void OnMessagePressed(object? sender, PointerPressedEventArgs e)
    {
        NotePress(e);
        _holdFired = false;
        _pressPointer = e.Pointer;
        _pressPoint = e.GetPosition(this);
        _pressMoved = false;
        _pressInBackEdge = SystemEdgeGestures.IsInBackEdge(this, _pressPoint);
        _stoppedFling = Environment.TickCount64 - _lastOffsetChangeTick < 80;
    }

    private void OnMessagePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_pressMoved && ReferenceEquals(e.Pointer, _pressPointer) && Point.Distance(_pressPoint, e.GetPosition(this)) > TapSlop)
            _pressMoved = true;
    }

    private void OnMessagePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(e.Pointer, _pressPointer))
        {
            _pressMoved = true;
            _pressPointer = null;
        }
    }

    private void OnMessageTapped(object? sender, TappedEventArgs e)
    {
        // A tap beside a selection only ends it.
        if (IsTextSelected)
        {
            CloseTextSelection();
            return;
        }

        if (_holdFired || _stoppedFling || Vm is not { } vm || MessageOf(e.Source) is not { } message)
            return;

        var part = PartOf(e.Source as Visual);
        if (vm.IsSelectionMode && part?.StartsWith(MmsPart, StringComparison.Ordinal) == true)
            part = "bubble";

        switch (part)
        {
            case "failed":
                Retry(vm, message);
                break;

            case "reaction":
                if (message.HasReactionFailed)
                    RetryReaction(vm, message);
                break;

            case "copycode":
                if (vm.IsSelectionMode)
                    vm.ToggleMessageSelection(message);
                else
                    CopyCode(message);
                break;

            case "bubble":
                if (vm.IsSelectionMode)
                    vm.ToggleMessageSelection(message);
                else if (message.HasLink && LinkAt(e, message) is { } link)
                    ShowLinkMenu(message, link.Span, link.Anchor);
                else if (message.OnlyLine is not null)
                    OnMmsPartTapped("mms.line", message, e);
                else if (!message.IsOutgoing)
                {
                    vm.ToggleSimTag(message);
                    NoteSimToggled(message);
                }
                break;

            case not null when part.StartsWith(MmsPart, StringComparison.Ordinal):
                OnMmsPartTapped(part, message, e);
                break;

            default:
                if (vm.IsSelectionMode)
                    vm.ToggleMessageSelection(message);
                break;
        }
    }

    private void OnMessageHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || _closing || !IsVisible || _stoppedFling ||
            _pressMoved || _pressInBackEdge || Vm is not { IsSelectionMode: false })
            return;

        CloseTextSelection();

        for (var visual = e.Source as Visual; visual is not null && !ReferenceEquals(visual, MessagesList); visual = visual.GetVisualParent())
        {
            if (visual is not Control { Tag: "bubble" } bubble)
                continue;

            if (bubble.DataContext is not ChatMessage message)
                return;

            // The finger is still down: its release must not count as a tap.
            _holdFired = true;
            e.Handled = true;
            TriggerHaptic(global::Android.Views.FeedbackConstants.LongPress);

            var origin = bubble.TranslatePoint(default, this) ?? default;
            OpenSelectionMenu(message, new MessageBounds(origin.Y, bubble.Bounds.Height, bubble.Bounds.Width));
            return;
        }

        // Held beside the bubble, on the row: ignore holds right at the horizontal screen edges where back swipes start.
        if (SystemEdgeGestures.IsNearHorizontalEdge(this, _pressPoint))
            return;

        // Held beside the bubble, on the row: the message is the first one picked in the selection mode.
        if (Vm is { } vm && MessageOf(e.Source) is { } row)
        {
            _holdFired = true;
            e.Handled = true;
            TriggerHaptic(global::Android.Views.FeedbackConstants.LongPress);
            CloseEmojiPanel();
            CloseAttachPanel(slide: false);
            SafePrependItems(() => vm.EnterSelectionMode(row));
        }
    }

    // The part of the row that was touched: the nearest ancestor that carries a marker in its Tag.
    private string? PartOf(Visual? source)
    {
        for (var visual = source; visual is not null && !ReferenceEquals(visual, MessagesList); visual = visual.GetVisualParent())
        {
            if (visual is Control { Tag: string tag })
                return tag;
        }

        return null;
    }

    // The link under the finger, if any, and where its text is on the page. The tap may have landed beside the text
    // (on the padding of the bubble), so the text block is looked up from the bubble, not from the tapped element.
    private (LinkSpan Span, Rect Anchor)? LinkAt(TappedEventArgs e, ChatMessage message)
    {
        var bubble = e.Source as Visual;
        while (bubble is not null && !ReferenceEquals(bubble, MessagesList) && bubble is not Control { Tag: "bubble" })
            bubble = bubble.GetVisualParent();

        if (bubble is not Control root || ReferenceEquals(root, MessagesList))
            return null;

        foreach (var visual in root.GetVisualDescendants())
        {
            if (visual is not TextBlock block || !ReferenceEquals(RichText.GetMessage(block), message))
                continue;

            if (RichText.LinkAt(block, e.GetPosition(block), message) is not { } hit)
                return null;

            var origin = block.TranslatePoint(hit.Bounds.TopLeft, this) ?? default;
            return (hit.Span, new Rect(origin, hit.Bounds.Size));
        }

        return null;
    }

    // The pill under a new message: the code is on the clipboard, and the pill says so for a moment.
    private async void CopyCode(ChatMessage message)
    {
        if (message.CopyableCode is not { } code || message.CodeCopied)
            return;

        TriggerHaptic();
        if (!OtpClipboard.Copy(Platform.AppContext, code))
            return;

        message.CodeCopied = true;
        await Task.Delay(CodeCopiedShown);
        message.CodeCopied = false;
    }

    private void ShowLinkMenu(ChatMessage message, LinkSpan span, Rect anchor)
    {
        TriggerHaptic();
        var shown = message.ShownText.Substring(span.Start, span.Length);
        var target = TextLinker.Target(message.ShownText, span);
        LinkPopup.Show(anchor, span.Kind, shown, target);
        if (span.Kind == LinkKind.Phone)
            _ = ShowLinkContactAsync(shown, target);
    }

    // A message whose outcome is unknown may already have arrived: sending it again needs a yes.
    private async void Retry(ChatViewModel vm, ChatMessage message)
    {
        var loc = LocalizationManager.Instance;
        var threadId = vm.Thread.ThreadId;
        if (message.IsUnconfirmed && (!await Dialogs.AlertAsync(
                loc["Chat_ResendTitle"], loc["Chat_ResendUnconfirmedMessage"], loc["Chat_ResendButton"], loc["Chat_Cancel"]) ||
            !IsStillOpen(threadId)))
            return;

        vm.Retry(message);
    }

    private async void RetryReaction(ChatViewModel vm, ChatMessage message)
    {
        TriggerHaptic();
        await vm.RetryReactionAsync(message);
    }

    // ---- Header, send, SIM --------------------------------------------------------------------

    private async void OnBack(object? sender, TappedEventArgs e)
    {
        if (BackRequested is not null)
            await BackRequested.Invoke();
    }

    private async void OnSend(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm || _sendHoldFired)
            return;

        // The same text again while the first one is still on its way: most likely sent again because it looked stuck.
        var loc = LocalizationManager.Instance;
        var threadId = vm.Thread.ThreadId;
        if (vm.IsUnsettled(vm.Draft) && (!await Dialogs.AlertAsync(
                loc["Chat_StillSendingTitle"], loc["Chat_StillSendingMessage"], loc["Chat_SendAnyway"], loc["Chat_Cancel"]) ||
            !IsStillOpen(threadId)))
            return;

        if (vm.HasMoreThanText || vm.Attachments.SendAtMillis is not null)
        {
            await SendAttachedAsync(vm);
            return;
        }

        var count = vm.Items.Count;
        vm.Send();
        NoteSent();
        if (vm.Items.Count > count)
            ScrollToEnd();
    }

    private void OnSimTap(object? sender, TappedEventArgs e)
    {
        if (Vm is not { ActiveSims.Count: > 1 } vm)
            return;

        vm.ToggleSim();
        TriggerHaptic();
    }

    // A tap inside a popup belongs to the popup: it must not reach the scrim or the page behind it.
    private void OnMenuTapEater(object? sender, TappedEventArgs e) => e.Handled = true;

    // ---- Message popup (hold) -----------------------------------------------------------------

    public void OpenSelectionMenu(ChatMessage msg, MessageBounds? bounds = null)
    {
        if (msg is null)
            return;

        if (Vm?.IsSelectionMode == true)
        {
            Vm.ToggleMessageSelection(msg);
            return;
        }

        CloseEmojiPanel();
        CloseAttachPanel(slide: false);
        _targetMessage = msg;
        _heldAnchors = MessagesList.CaptureAnchors();

        ElevatedBubbleBody.Text = msg.MenuText;
        ElevatedBubbleTime.Text = msg.Time;

        var isDark = ThemeState.IsDark;
        var side = msg.IsOutgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _targetAnchorX = msg.IsOutgoing ? 1.0 : 0.0;
        _bubbleRing ??= ElevatedBubbleBorder.BorderBrush;
        _bubbleShadow ??= ElevatedBubbleBorder.BoxShadow;
        if (msg.IsBigEmoji)
        {
            // Nothing is lifted but the emoji itself: no fill, ring or shadow around it.
            ElevatedBubbleBorder.Background = Palette.Transparent;
            ElevatedBubbleBorder.BorderBrush = Palette.Transparent;
            ElevatedBubbleBorder.BoxShadow = default;
            ElevatedBubbleBorder.BorderThickness = default;
            ElevatedBubbleBorder.Padding = msg.EmojiPadding;
            ElevatedBubbleBody.FontSize = msg.EmojiSize;
        }
        else
        {
            ElevatedBubbleBorder.BorderThickness = BubbleRingThickness;
            ElevatedBubbleBorder.Padding = BubblePadding;
            ElevatedBubbleBorder.BorderBrush = _bubbleRing;
            ElevatedBubbleBorder.BoxShadow = _bubbleShadow.Value;
            ElevatedBubbleBody.FontSize = TextScale.Body;
            if (msg.IsOutgoing)
            {
                ElevatedBubbleBorder.Background = Palette.Accent(AccentRole.Bubble);
                ElevatedBubbleBody.Foreground = Palette.Accent(AccentRole.OnBubble);
            }
            else
            {
                ElevatedBubbleBorder.Background = ChatMessage.IncomingBubbleBg;
                ElevatedBubbleBody.Foreground = isDark ? Palette.Brush("#E8EAED") : Palette.Brush("#1B1E24");
            }
        }

        ElevatedBubbleBorder.HorizontalAlignment = side;
        ElevatedMetadataGroup.HorizontalAlignment = side;
        ReactionDock.HorizontalAlignment = side;
        ContextActionMenu.HorizontalAlignment = side;

        CopyUrlActionRow.IsVisible = msg.HasUrl;
        MenuCopyRow.IsVisible = msg.Body.Length > 0;
        MenuReportRow.IsVisible = global::Gheychi.App.AppBuildFeatures.FeedbackAndSpamReportingEnabled && !msg.IsOutgoing && msg.Body.Length > 0;

        // A message still in the send delay is not stored yet: only copying makes sense.
        var stored = !msg.IsHeld;
        MenuStarRow.IsVisible = stored;
        MenuDividerTop.IsVisible = stored;
        MenuSelectRow.IsVisible = stored;
        MenuInfoRow.IsVisible = stored;
        MenuDividerBottom.IsVisible = stored;
        MenuDeleteRow.IsVisible = stored;

        var loc = LocalizationManager.Instance;
        MenuStarLabel.Text = msg.IsStarred ? loc["Chat_Unstar"] : loc["Chat_Star"];
        MenuStarIcon.Data = msg.IsStarred
            ? _starFillIcon ??= this.FindResource("Icon.StarFill") as Geometry
            : _starIcon ??= this.FindResource("Icon.Star") as Geometry;

        var screenH = Bounds.Height > 0 ? Bounds.Height : 800.0;
        var bubbleY = bounds?.Y ?? (screenH * 0.4);

        if (bubbleY > screenH * 0.52)
            OverlayContent.VerticalAlignment = VerticalAlignment.Bottom;
        else if (bubbleY < screenH * 0.28)
            OverlayContent.VerticalAlignment = VerticalAlignment.Top;
        else
            OverlayContent.VerticalAlignment = VerticalAlignment.Center;

        // A big emoji sizes to itself: the row's width leaves no room for it to wrap onto a second line.
        ElevatedBubbleBorder.Width = bounds is { Width: > 0 } && !msg.IsBigEmoji ? bounds.Width + 8 : double.NaN;

        SelectionOverlay.IsVisible = true;
        SelectionOverlay.Opacity = 0;
        var replies = Gheychi.App.Services.AppPreferences.ShowQuickReplies && !msg.IsOutgoing && Vm?.CanReply == true
            ? Gheychi.App.Services.AppPreferences.QuickReplies
            : [];
        // A reaction is an SMS with the message's text in it, which a multimedia message does not go into. A group gets no SMS.
        var canReact = msg.Mms is null && Vm?.Thread.IsGroup != true;
        ReactionRow.IsVisible = QuickRepliesDivider.IsVisible = canReact;
        ReactionDock.IsVisible = !msg.IsOutgoing && (canReact || replies.Length > 0);
        QuickRepliesPanel.IsVisible = replies.Length > 0;
        QuickRepliesList.ItemsSource = replies;
        SelectionOverlay.UpdateLayout();

        _ = OverlayAnimator.FadeAsync(SelectionOverlay, 0, 1, OverlayOpen);
        _ = ScaleAsync(ElevatedBubbleBorder, 1.0, 1.02, OverlayOpen, _targetAnchorX);
        _ = OverlayAnimator.SlideYAsync(ReactionDock, 8, 0, OverlayOpen, decelerate: true);
        _ = OverlayAnimator.SlideYAsync(ContextActionMenu, -8, 0, OverlayOpen, decelerate: true);
    }

    private async void OnDismissSelectionOverlay(object? sender, TappedEventArgs e)
    {
        await DismissSelectionOverlayAsync();
    }

    private async Task DismissSelectionOverlayAsync()
    {
        if (!SelectionOverlay.IsVisible)
            return;

        try
        {
            _ = ScaleAsync(ElevatedBubbleBorder, 1.02, 1.0, OverlayClose, _targetAnchorX);
            await OverlayAnimator.FadeAsync(SelectionOverlay, 1, 0, OverlayClose);
        }
        catch
        {
        }
        finally
        {
            SelectionOverlay.IsVisible = false;
            ElevatedBubbleBorder.Width = double.NaN;
            RestoreHeldPlace();
        }
    }

    private void RestoreHeldPlace()
    {
        if (_heldAnchors is { Length: > 0 } anchors)
            MessagesList.RestoreAnchor(anchors);
    }

    // The header and the checkboxes change with the mode, and the list must not move with them.
    private void ExitSelection() => SafePrependItems(() => Vm?.ExitSelectionMode());

    // A compositor scale about the bubble's near edge, like the slides in OverlayAnimator.
    private static async Task ScaleAsync(Control control, double from, double to, TimeSpan duration, double anchorX)
    {
        if (ElementComposition.GetElementVisual(control) is not { } visual)
            return;

        var easing = to > from ? (IEasing)new CubicEaseOut() : new CubicEaseIn();
        visual.CenterPoint = new Vector3D(control.Bounds.Width * anchorX, control.Bounds.Height / 2, 0);
        var animation = visual.Compositor.CreateVector3DKeyFrameAnimation();
        animation.Target = "Scale";
        animation.InsertKeyFrame(0f, new Vector3D(from, from, 1), easing);
        animation.InsertKeyFrame(1f, new Vector3D(to, to, 1), easing);
        animation.Duration = duration;
        visual.StartAnimation("Scale", animation);

        await Task.Delay(duration + TimeSpan.FromMilliseconds(20));
        visual.StopAnimation("Scale");
        visual.Scale = new Vector3D(to, to, 1);
    }

    // The dock offers exactly the 6 emoji with Tapback verbs — the only ones
    // iPhone/Google Messages can link to the original message (see MapEmojiToVerb).
    private void OnReactionThumbTapped(object? sender, TappedEventArgs e) => ApplyReaction("👍");
    private void OnReactionHeartTapped(object? sender, TappedEventArgs e) => ApplyReaction("❤️");
    private void OnReactionJoyTapped(object? sender, TappedEventArgs e) => ApplyReaction("😂");
    private void OnReactionDislikeTapped(object? sender, TappedEventArgs e) => ApplyReaction("👎");
    private void OnReactionEmphasizeTapped(object? sender, TappedEventArgs e) => ApplyReaction("‼️");
    private void OnReactionQuestionTapped(object? sender, TappedEventArgs e) => ApplyReaction("❓");

    private async void ApplyReaction(string emoji)
    {
        if (_targetMessage is not null && Vm is not null)
        {
            TriggerHaptic();
            await Vm.SetReactionAsync(_targetMessage, emoji);
        }
        await DismissSelectionOverlayAsync();
    }

    // Only put in the box, never sent: a slip of the finger would cost a message.
    private async void OnQuickReplyTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is string reply && Vm is { } vm)
        {
            vm.Draft = QuickReplies.AddTo(vm.Draft, reply);
            TriggerHaptic();
        }
        await DismissSelectionOverlayAsync();
    }

    private async void OnCopyUrlTapped(object? sender, TappedEventArgs e)
    {
        if (_targetMessage is not null && !string.IsNullOrEmpty(_targetMessage.Link))
        {
            await Clipboard.Default.SetTextAsync(_targetMessage.Link);
            TriggerHaptic();
        }
        await DismissSelectionOverlayAsync();
    }

    private async void OnCopyTextTapped(object? sender, TappedEventArgs e)
    {
        if (_targetMessage is not null)
            await CopyAsync(_targetMessage.Body);
        await DismissSelectionOverlayAsync();
    }

    // Android takes what is copied in one piece of about 1 MB, and a few long multimedia messages together are more.
    private static async Task<bool> CopyAsync(string text)
    {
        try
        {
            await Clipboard.Default.SetTextAsync(text);
            TriggerHaptic();
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Copying failed: {ex.GetType().Name}");
            Toast.Show(LocalizationManager.Instance["Chat_CopyTooLong"]);
            return false;
        }
    }

    private async void OnMenuStarTapped(object? sender, TappedEventArgs e)
    {
        if (_targetMessage is not null && Vm is not null)
        {
            await Vm.ToggleStarAsync(_targetMessage);
            TriggerHaptic();
        }
        await DismissSelectionOverlayAsync();
    }

    private async void OnMenuSelectMoreTapped(object? sender, TappedEventArgs e)
    {
        var target = _targetMessage;
        await DismissSelectionOverlayAsync();
        if (target is not null && Vm is not null)
        {
            CloseEmojiPanel();
            CloseAttachPanel(slide: false);
            SafePrependItems(() => Vm.EnterSelectionMode(target));
            TriggerHaptic();
        }
    }

    // The full date and time, on the calendar picked in Settings; written out by hand so the culture's own calendar does not decide.
    private static string FormatInfoTime(DateTime time)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        string date;
        if (DateFormattingService.UsesSolar(System.Globalization.CultureInfo.CurrentUICulture))
        {
            var pc = new System.Globalization.PersianCalendar();
            date = $"{pc.GetYear(time):D4}-{pc.GetMonth(time):D2}-{pc.GetDayOfMonth(time):D2}";
        }
        else
        {
            date = time.ToString("yyyy-MM-dd", invariant);
        }

        return $"{date} {time.ToString("HH:mm:ss", invariant)}";
    }

    private async void OnMenuInfoTapped(object? sender, TappedEventArgs e)
    {
        var msg = _targetMessage?.Current;
        await DismissSelectionOverlayAsync();
        if (msg is null)
            return;

        var loc = LocalizationManager.Instance;
        InfoTypeLabel.Text = msg.Mms is null ? msg.IsOutgoing ? loc["Chat_InfoSent"] : loc["Chat_InfoReceived"]
            : msg.MmsBytes > 0 ? $"MMS · {ChatMessage.SizeText(msg.MmsBytes)}"
            : "MMS";
        InfoTimeLabel.Text = FormatInfoTime(msg.Timestamp);
        InfoStatusLabel.Text = SmsStatusHelper.GetInfoStatus(msg.IsOutgoing, msg.HasFailed, msg.IsDelivered, msg.IsSending, msg.IsUnconfirmed) switch
        {
            MessageInfoStatus.Received => loc["Chat_InfoReceived"],
            MessageInfoStatus.Delivered => loc["Chat_InfoDelivered"],
            MessageInfoStatus.Failed => loc["Chat_InfoFailed"],
            MessageInfoStatus.Sending => loc["Chat_InfoSending"],
            MessageInfoStatus.Unconfirmed => loc["Chat_InfoUnconfirmed"],
            _ => loc["Chat_InfoSent"],
        };
        var reason = msg.HasFailed && msg.IsOutgoing ? Vm?.FailureReasonOf(msg) : null;
        InfoReasonLabel.Text = reason ?? string.Empty;
        InfoReasonRow.IsVisible = !string.IsNullOrEmpty(reason);
        InfoSimLabel.Text = !string.IsNullOrWhiteSpace(msg.CarrierName)
            ? $"{loc["Chat_InfoSim"]} {msg.SimSlot} ({msg.CarrierName})"
            : msg.SimSlot > 0 ? $"{loc["Chat_InfoSim"]} {msg.SimSlot}" : string.Empty;

        MessageInfoModal.IsVisible = true;
        MessageInfoModal.Opacity = 0;
        _ = OverlayAnimator.FadeAsync(MessageInfoModal, 0, 1, ButtonFade);
    }

    private async Task CloseInfoModalAsync()
    {
        try { await OverlayAnimator.FadeAsync(MessageInfoModal, 1, 0, ButtonFade); } catch { }
        MessageInfoModal.IsVisible = false;
    }

    private async void OnCloseInfoModalTapped(object? sender, TappedEventArgs e)
    {
        await CloseInfoModalAsync();
    }

    private async void OnMenuDeleteTapped(object? sender, TappedEventArgs e)
    {
        var target = _targetMessage;
        await DismissSelectionOverlayAsync();
        if (target is null || Vm is null)
            return;

        var loc = LocalizationManager.Instance;
        var confirm = await Dialogs.AlertAsync(
            loc["Chat_DeleteSingleConfirmTitle"],
            loc["Chat_DeleteSingleConfirmMessage"],
            loc["Chat_DeleteConfirmButton"],
            loc["Chat_Cancel"]);

        if (confirm)
        {
            if (!await Vm.DeleteMessageAsync(target))
                Toast.Show(loc["Chat_DeleteFailed"]);
        }
    }

    private async void OnMenuReportTapped(object? sender, TappedEventArgs e)
    {
#if !GOOGLE_PLAY
        var msg = _targetMessage;
        await DismissSelectionOverlayAsync();
        if (msg is not null)
            await SpamReport.SubmitAsync(msg.Body, isSpam: true);
#endif
    }

    // ---- Selection mode -----------------------------------------------------------------------

    private void OnExitSelectionMode(object? sender, TappedEventArgs e)
    {
        ExitSelection();
    }

    private void OnSelectAllTapped(object? sender, TappedEventArgs e)
    {
        Vm?.SelectAllMessages();
    }

    private async void OnCopySelectedTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null)
            return;
        var text = Vm.GetSelectedMessagesText();
        if (string.IsNullOrEmpty(text))
            Toast.Show(LocalizationManager.Instance["Chat_CopyNothing"]);
        else if (await CopyAsync(text))
            ExitSelection();
    }

    private async void OnStarSelectedTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not null)
        {
            await Vm.StarSelectedMessagesAsync();
            TriggerHaptic();
            ExitSelection();
        }
    }

    private async void OnDeleteSelectedTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is null || Vm.SelectedCount == 0)
            return;

        var loc = LocalizationManager.Instance;
        var title = string.Format(loc["Chat_DeleteMultipleConfirmTitle"], Vm.SelectedCount);
        var message = string.Format(loc["Chat_DeleteMultipleConfirmMessage"], Vm.SelectedCount);

        var confirm = await Dialogs.AlertAsync(
            title,
            message,
            loc["Chat_DeleteConfirmButton"],
            loc["Chat_Cancel"]);

        if (confirm)
        {
            if (!await Vm.DeleteSelectedMessagesAsync())
                Toast.Show(loc["Chat_DeleteFailed"]);
        }
    }

    /// <summary>False while something is open in the chat that a back press would close first.</summary>
    public bool CanSwipeAway =>
        !_emojiOpen && !_attachOpen && !IsTextSelected && !LinkPopup.IsOpen && !MenuMotion.IsOpen(HeaderMenuOverlay) && !IsSearching &&
        !MessageInfoModal.IsVisible && !SelectionOverlay.IsVisible && Vm?.IsSelectionMode != true;

    public bool HandleBack()
    {
        if (_emojiOpen)
        {
            CloseEmojiPanel();
            return true;
        }

        if (_attachOpen)
        {
            CloseAttachPanel();
            return true;
        }

        if (IsTextSelected)
        {
            CloseTextSelection();
            return true;
        }

        if (LinkPopup.IsOpen)
        {
            LinkPopup.Hide();
            return true;
        }

        if (MenuMotion.IsOpen(HeaderMenuOverlay))
        {
            MenuMotion.Close(HeaderMenuOverlay);
            return true;
        }

        if (IsSearching)
        {
            CloseSearch();
            return true;
        }

        if (MessageInfoModal.IsVisible)
        {
            _ = CloseInfoModalAsync();
            return true;
        }

        if (SelectionOverlay.IsVisible)
        {
            _ = DismissSelectionOverlayAsync();
            return true;
        }

        if (Vm?.IsSelectionMode == true)
        {
            ExitSelection();
            return true;
        }

        return false;
    }

    internal static void TriggerHaptic(global::Android.Views.FeedbackConstants feedback = global::Android.Views.FeedbackConstants.ContextClick)
    {
        try
        {
            if (Platform.CurrentActivity?.Window?.DecorView is { } decor)
                decor.PerformHapticFeedback(feedback);
        }
        catch
        {
        }
    }
}
