using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gheychi.App.Controls;
using Gheychi.App.Gestures;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Services;
using Gheychi.App.Ui;
using Gheychi.App.ViewModels;
using Gheychi.Core.Folders;
using Gheychi.Core.Models;
using Gheychi.Core.Services;

namespace Gheychi.App.Pages;

public partial class MessagesPage : UserControl, IPageSwipeClient
{
    private const double RowHeight = 76;
    private const int PreloadBuffer = 3;
    private const int RecentSuggestionCount = 5;

    private const int ArchiveZIndex = 1;
    private const int ComposeZIndex = 2;
    // Under the chat, so a result opens its chat straight over the results (search and compose are never open together).
    private const int SearchZIndex = 2;
    private const int ShareZIndex = 2;
    private const int OverlayZIndex = 3;
    private const int ProfileZIndex = 4;
    private const int PhotoZIndex = 5;
    private const double InboxParallax = 0.25;

    private bool _animating;
    private long _lastScrollTime;
    private bool _timerRunning;
    private bool _topRestorePending;
    private long _lastTappedThreadId;
    private long _lastTappedThreadTick;
    private bool _holdFired;
    private bool _pressInBackEdge;
    private bool _overlaysWarmedUp;
    private bool _earlyPreloadStarted;
    private bool _inboxShown;
    private bool _composeBusy;
    private bool _archiveOpen;
    private bool _swipeDragging;
    private ScrollViewer? _threadsScroll;
    private readonly RowReorder _reorder;
    private ThreadItem? _toggleOnRelease;
    private bool _selectedByHold;

    private ChatView? _chatOverlay;
    private SearchView? _searchOverlay;
    private ComposeView? _composeOverlay;
    private ArchiveView? _archiveOverlay;
    private ShareView? _shareOverlay;
    private string? _sharedText;
    private IReadOnlyList<global::Android.Net.Uri>? _sharedPhotos;
    private ProfileView? _profileOverlay;
    private SpamOverlay? _spamPopup;
    private PhotoViewer? _photoViewer;
    private Control? _warming;

    private MessagesViewModel? Vm => DataContext as MessagesViewModel;

    /// <inheritdoc cref="MessagesViewModel.CachedInboxTried"/>
    internal Task CachedInboxTried => Vm?.CachedInboxTried ?? Task.CompletedTask;

    // ChatView (1000+ lines of XAML) and SearchView are only needed once the user opens them; they are built when first
    // needed or by the warm-up, so the first inbox frame does not wait for them.
    private ChatView ChatOverlay => _chatOverlay ??= CreateChatOverlay();
    private SearchView SearchOverlay => _searchOverlay ??= CreateSearchOverlay();
    private ComposeView ComposeOverlay => _composeOverlay ??= CreateComposeOverlay();
    private ArchiveView ArchiveOverlay => _archiveOverlay ??= CreateArchiveOverlay();
    private ShareView ShareOverlay => _shareOverlay ??= CreateShareOverlay();
    private ProfileView ProfileOverlay => _profileOverlay ??= CreateProfileOverlay();
    private bool IsChatClosed => _chatOverlay is null || !_chatOverlay.IsVisible || ReferenceEquals(_chatOverlay, _warming);
    private bool IsSearchClosed => _searchOverlay is null || !_searchOverlay.IsVisible || ReferenceEquals(_searchOverlay, _warming);
    private bool IsComposeClosed => _composeOverlay is null || !_composeOverlay.IsVisible || ReferenceEquals(_composeOverlay, _warming);
    private bool IsShareClosed => _shareOverlay is null || !_shareOverlay.IsVisible;
    private bool IsProfileClosed => _profileOverlay is null || !_profileOverlay.IsVisible || ReferenceEquals(_profileOverlay, _warming);

    private static Panel Overlays => MainView.Current!.Overlays;

    private static ISmsService? SmsService => IPlatformApplication.Current?.Services.GetService<ISmsService>();

    public MessagesPage()
        : this(null)
    {
    }

    public MessagesPage(MessagesViewModel? vm)
    {
        // Resolve the view model first: it starts loading the cached inbox on a worker thread while the XAML below is built.
        var viewModel = vm ?? IPlatformApplication.Current?.Services.GetService<MessagesViewModel>() ?? new MessagesViewModel();
        Services.StartupTiming.Mark("messagespage.vm");
        InitializeComponent();
        Services.StartupTiming.Mark("messagespage.xaml");
        DataContext = viewModel;
        viewModel.PreloadTargets = VisibleThreads;
        viewModel.FolderSwitching += () => ThreadsList.Opacity = 0;
        viewModel.FolderSwitched += OnFolderSwitched;
        viewModel.Threads.CollectionChanged += (_, _) => KeepInboxAtTop();
        Ui.RowPressEffect.Attach(ThreadsList, ThreadsHost);

        // The pinned rows at the top of the list are moved by holding one and dragging it.
        _reorder = new RowReorder(
            ThreadsList, RowHeight, () => Vm?.PinnedCount ?? 0,
            () => Vm?.BeginReorder(), (from, to) => Vm?.MovePinned(from, to), () => Vm?.EndReorder());
        ThreadsList.AddHandler(PointerMovedEvent, (_, e) => _reorder.OnMoved(e), RoutingStrategies.Tunnel, handledEventsToo: true);
        ThreadsList.AddHandler(PointerReleasedEvent, OnThreadsReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        ThreadsList.AddHandler(PointerCaptureLostEvent, (_, e) => _reorder.OnCaptureLost(e), RoutingStrategies.Tunnel, handledEventsToo: true);

        // Releasing a finger that held a row can also report a tap; the next press starts a new gesture.
        ThreadsList.AddHandler(PointerPressedEvent, (_, e) =>
        {
            _holdFired = false;
            _pressInBackEdge = SystemEdgeGestures.IsInBackEdge(this, e.GetPosition(this));
            _toggleOnRelease = null;
            _selectedByHold = false;
            _reorder.OnPressed(e);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        ThreadsList.TemplateApplied += (_, e) =>
        {
            _threadsScroll = e.NameScope.Find<ScrollViewer>("ThreadsScroll");
            if (_threadsScroll is not null)
                _threadsScroll.ScrollChanged += OnThreadsScrolled;
        };

        // Opened from a notification on a cold start: show the chat, not an inbox that is about to be covered.
        if (ChatLaunchRequests.HasPending || ExternalSendRequests.HasPendingAddress)
        {
            InboxLayer.IsVisible = false;
            _ = ChatOverlay;

            // Whatever happens to the request, a blank page is never left behind.
            DispatcherTimer.RunOnce(() =>
            {
                if (!ChatLaunchRequests.HasPending && !ExternalSendRequests.HasPending)
                    RevealInbox();
            }, TimeSpan.FromSeconds(4));
        }

        Services.StartupTiming.Mark("messagespage.end");
    }

    // ---- Overlay creation -----------------------------------------------------------------------

    private ChatView CreateChatOverlay()
    {
        var chat = new ChatView { IsVisible = false, ZIndex = OverlayZIndex };
        chat.BackRequested += CloseChatAsync;
        chat.ProfileRequested += OnChatProfileRequested;
        chat.SectionRequested += OnChatSectionRequested;
        chat.ArchiveRequested += archive => OnProfileArchiveRequested(chat, archive);
        chat.ConversationRequested += OnChatConversationRequested;
        chat.PhotoRequested += OnChatPhotoRequested;
        chat.IsArchivedLookup = IsArchived;
        Overlays.Children.Add(chat);
        return chat;
    }

    private SearchView CreateSearchOverlay()
    {
        var search = new SearchView { IsVisible = false, ZIndex = SearchZIndex };
        search.BackRequested += OnCloseSearchRequested;
        search.SearchResultTapped += OnSearchResultTapped;
        Overlays.Children.Add(search);
        return search;
    }

    private ComposeView CreateComposeOverlay()
    {
        var compose = new ComposeView { IsVisible = false, ZIndex = ComposeZIndex };
        compose.BackRequested += (_, _) => _ = CloseComposeAsync();
        compose.RecipientChosen += OnComposeRecipientChosen;
        Overlays.Children.Add(compose);
        return compose;
    }

    private ArchiveView CreateArchiveOverlay()
    {
        var archive = new ArchiveView { IsVisible = false, ZIndex = ArchiveZIndex };
        archive.BackRequested += OnArchiveBackRequested;
        archive.ThreadOpened += OnArchiveThreadOpened;
        if (Vm != null)
            archive.Initialize(Vm);
        Overlays.Children.Add(archive);
        return archive;
    }

    private ShareView CreateShareOverlay()
    {
        var share = new ShareView { IsVisible = false, ZIndex = ShareZIndex };
        share.BackRequested += (_, _) => _ = CloseShareAsync();
        share.ThreadChosen += OnShareThreadChosen;
        share.NumberChosen += OnShareNumberChosen;
        Overlays.Children.Add(share);
        return share;
    }

    private ProfileView CreateProfileOverlay()
    {
        var profile = new ProfileView { IsVisible = false, ZIndex = ProfileZIndex };
        profile.BackRequested += (_, _) => _ = CloseProfileAsync();
        profile.TextRequested += OnProfileTextRequested;
        profile.SearchRequested += OnProfileSearchRequested;
        profile.ArchiveRequested += OnProfileArchiveRequested;
        profile.MessageRequested += OnProfileMessageRequested;
        profile.SpamMenuRequested += (_, item) => SpamPopup.ShowMenu(item);
        Overlays.Children.Add(profile);
        return profile;
    }

    // The profile's spam list opens the same restore/report popup the Spam tab uses, above everything else.
    private SpamOverlay SpamPopup => _spamPopup ??= CreateSpamPopup();

    private SpamOverlay CreateSpamPopup()
    {
        var popup = new SpamOverlay { ZIndex = ProfileZIndex + 1 };
        Overlays.Children.Add(popup);
        return popup;
    }

    // ---- Tab lifecycle --------------------------------------------------------------------------

    private DefaultAppPrompt? _defaultAppPrompt;

    private bool IsDefaultAppGateShown => _defaultAppPrompt?.IsVisible == true;

    // Back from the default-app prompt the answer is known only once the app is in front again.
    private void UpdateDefaultAppGate()
    {
        var gated = SmsService is { } sms && !sms.IsDefaultSmsApp();
        if (gated && _defaultAppPrompt is null)
        {
            _defaultAppPrompt = new DefaultAppPrompt();
            _defaultAppPrompt.Tapped += OnNotDefaultTapEater;
            _defaultAppPrompt.SetDefaultButton.Tapped += OnSetDefaultTapped;
            DefaultAppPromptHost.Children.Add(_defaultAppPrompt);
        }

        if (_defaultAppPrompt is not null)
            _defaultAppPrompt.IsVisible = gated;
        ThreadsList.IsVisible = !gated;
    }

    private void OnAppResumed() => MainThread.BeginInvokeOnMainThread(UpdateDefaultAppGate);

    private void OnSetDefaultTapped(object? sender, TappedEventArgs e) => _ = SmsService?.EnsureDefaultSmsAppAsync();

    private void OnNotDefaultTapEater(object? sender, TappedEventArgs e) => e.Handled = true;

    /// <summary>The Messages tab came to the front.</summary>
    public async void OnShown()
    {
        _inboxShown = true;
        UpdateDefaultAppGate();
        MainActivity.Resumed -= OnAppResumed;
        MainActivity.Resumed += OnAppResumed;
        PageSwipe.Client = this;
        ChatLaunchRequests.Requested -= OnChatLaunchRequested;
        ChatLaunchRequests.Requested += OnChatLaunchRequested;
        ExternalSendRequests.Requested -= OnExternalSendRequested;
        ExternalSendRequests.Requested += OnExternalSendRequested;

        // A tapped notification gets its chat before the inbox starts loading: the chat view is the slow part to
        // build, and the inbox behind it only has to be ready by the time the chat is closed. While the activity is
        // still resuming this is left to OnChatLaunchRequested.
        if (ChatPresence.IsAppVisible)
        {
            await OpenRequestedChatAsync();
            await OpenExternalAsync();
        }

        try
        {
            if (Vm != null)
                await Vm.InitializeAsync();
        }
        catch (Exception ex)
        {
            // async void: a failed permission request or snapshot read must not terminate the app.
            System.Diagnostics.Debug.WriteLine($"Inbox initialize failed: {ex}");
        }

        if (!_earlyPreloadStarted)
        {
            _earlyPreloadStarted = true;
            _ = PreloadWhenQuietAsync();
        }

        if (!_overlaysWarmedUp)
        {
            _overlaysWarmedUp = true;
            _ = WarmUpOverlaysAsync();
        }
    }

    // The chats in view are read as soon as the inbox has settled, not after every screen below has been built (that
    // took ten seconds or more): the reading is on worker threads and waits for the finger by itself.
    private async Task PreloadWhenQuietAsync()
    {
        await Task.Delay(600);
        await WaitForQuietAsync();
        Vm?.EnableChatPreload();
    }

    /// <summary>Another tab came to the front.</summary>
    public void OnHidden()
    {
        _inboxShown = false;
        _reorder.Cancel();
        // The photo viewer is over the tabs: left open, it would hide the page a notification asked for.
        _photoViewer?.Park();
        // A selection or an open menu does not wait for the user to come back to the tab.
        CloseSelectBox();
        Vm?.ExitSelectionMode();
        MainActivity.Resumed -= OnAppResumed;
        ChatLaunchRequests.Requested -= OnChatLaunchRequested;
        ExternalSendRequests.Requested -= OnExternalSendRequested;
        if (ReferenceEquals(PageSwipe.Client, this))
            PageSwipe.Client = null;
    }

    // Build the overlays once the inbox is on screen, so the first chat/search/compose open does not pay for building
    // their views. Each is built in one UI-thread step, so they are built one at a time, only while nobody is touching
    // the screen, with a pause in between.
    private async Task WarmUpOverlaysAsync()
    {
        try
        {
            await Task.Delay(2500);
            await WaitForInboxQuietAsync();
            await WarmAsync(ChatOverlay, () => IsChatClosed);

            await Task.Delay(1000);
            await WaitForInboxQuietAsync();
            await WarmAsync(SearchOverlay, () => IsSearchClosed);

            await Task.Delay(1000);
            await WaitForInboxQuietAsync();
            if (Vm is not null)
                ComposeOverlay.SetRecent(BuildRecentRows());
            await ComposeOverlay.PreloadContactsAsync();
            await WarmAsync(ComposeOverlay, () => IsComposeClosed);

            await Task.Delay(1000);
            await WaitForInboxQuietAsync();
            await WarmAsync(ArchiveOverlay, () => !_archiveOpen && !_swipeDragging);

            await Task.Delay(1000);
            await WaitForInboxQuietAsync();
            await WarmAsync(ProfileOverlay, () => IsProfileClosed);

            // Reading chats ahead is background work that would compete with the screens above.
            await Task.Delay(1500);
            await WaitForQuietAsync();
            if (Vm is { ChatPreloadEnabled: false })
                Vm.EnableChatPreload();

            await Task.Delay(1500);
            await WaitForQuietAsync();
            if (IPlatformApplication.Current?.Services.GetService<Gheychi.Core.Spam.ISpamClassifier>() is { } spamClassifier)
                await Task.Run(() => spamClassifier.WarmUpAsync());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Warming up the overlays failed: {ex}");
        }
    }

    // A parked overlay is collapsed, so measure and layout skip it. It is shown once, invisibly, so that its first
    // measure, layout and row creation happen now and not on the tap that opens it.
    private async Task WarmAsync(Control overlay, Func<bool> isParked)
    {
        if (!isParked())
            return;

        _warming = overlay;
        overlay.Opacity = 0;
        overlay.IsHitTestVisible = false;
        overlay.IsVisible = true;
        await Task.Delay(250);

        // A real open during the wait has already taken the overlay over (EndWarm); otherwise it goes back to parked.
        if (ReferenceEquals(_warming, overlay))
        {
            _warming = null;
            overlay.IsVisible = false;
            overlay.Opacity = 1;
            overlay.IsHitTestVisible = true;
        }
    }

    // An overlay that is being warmed is visible but counts as closed; a real open ends the warm-up first. A different
    // overlay than the one opening goes back to parked, so it does not stay on screen under or over it.
    private void EndWarm(Control opening)
    {
        if (_warming is not { } warming)
            return;

        _warming = null;
        if (!ReferenceEquals(warming, opening))
            warming.IsVisible = false;
        warming.Opacity = 1;
        warming.IsHitTestVisible = true;
    }

    // While an overlay covers the whole screen the inbox under it is collapsed too: typing in a chat must not lay out
    // the inbox list behind it.
    private void CoverInbox()
    {
        if (!IsChatClosed || !IsSearchClosed || !IsComposeClosed || !IsShareClosed)
            InboxLayer.IsVisible = false;
    }

    private void UncoverInbox() => InboxLayer.IsVisible = true;

    private async Task WaitForQuietAsync()
    {
        while (!IsQuiet)
            await Task.Delay(200);
    }

    private bool IsQuiet => Environment.TickCount64 - _lastScrollTime >= 500 && UserActivity.IsIdle(700);

    // Building a screen is one long UI-thread step. Done while another tab is up, it froze the tab the user had just opened.
    private async Task WaitForInboxQuietAsync()
    {
        while (!_inboxShown || !IsQuiet)
            await Task.Delay(200);
    }

    // ---- Inbox list -----------------------------------------------------------------------------

    private void OnTitleTapped(object? sender, TappedEventArgs e) => ScrollAnimator.ToTop(_threadsScroll);

    private void OnThreadsScrolled(object? sender, ScrollChangedEventArgs e)
    {
        _lastScrollTime = Environment.TickCount64;

        if (!_timerRunning)
        {
            // Background chat warm-up reads SMS/SQLite and allocates heavily; keep it off the CPU for the duration of a scroll burst.
            ChatViewModel.CancelPreload();
            _timerRunning = true;
            _ = CheckScrollIdleAsync();
        }
    }

    private async Task CheckScrollIdleAsync()
    {
        while (true)
        {
            await Task.Delay(350);
            if (Environment.TickCount64 - _lastScrollTime >= 350)
            {
                _timerRunning = false;
                OnScrollSettled();
                break;
            }
        }
    }

    private void OnScrollSettled() => Vm?.StartChatPreload();

    // A row put at the top while the list sits at the top lands above the viewport: the scroll presenter's anchoring
    // follows the old first row at a sub-pixel offset, and the panel keeps that row at 0 when its viewport start is not
    // exactly 0. ScrollIntoView(0) re-anchors the panel on row 0 (ScrollToHome is a no-op when the offset is already 0).
    // Read here, before the change is laid out, so the offset is still the one the user left.
    private void KeepInboxAtTop()
    {
        if (_topRestorePending || _threadsScroll is not { Offset.Y: < 1 })
            return;

        _topRestorePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _topRestorePending = false;
            if (ThreadsList.ItemCount > 0)
                ThreadsList.ScrollIntoView(0);
        }, DispatcherPriority.Loaded);
    }

    // What is on screen plus a few rows each side, which the list has built or is about to build. Read from the scroll
    // viewer, not from the last scroll event: the list can be showing rows it was never scrolled to.
    private List<ThreadItem>? VisibleThreads()
    {
        if (Vm is not { } vm || vm.Threads.Count == 0 || _threadsScroll is not { Viewport.Height: > 0 } scroll)
            return null;

        var first = (int)(scroll.Offset.Y / RowHeight);
        var last = (int)((scroll.Offset.Y + scroll.Viewport.Height) / RowHeight);
        var start = Math.Max(0, first - PreloadBuffer);
        var end = Math.Min(vm.Threads.Count - 1, last + PreloadBuffer);
        if (end < start)
            return null;

        // The rows in view come first, then the ones beside them, nearest first.
        var middle = (first + last) / 2.0;
        return Enumerable.Range(start, end - start + 1)
            .OrderBy(index => index >= first && index <= last ? 0 : 1)
            .ThenBy(index => Math.Abs(index - middle))
            .Select(index => vm.Threads[index])
            .ToList();
    }

    private static ThreadItem? ThreadFrom(RoutedEventArgs e) =>
        (e.Source as StyledElement)?.DataContext as ThreadItem;

    private void OnThreadsTapped(object? sender, TappedEventArgs e)
    {
        if (_holdFired || _animating || _reorder.IsBusy || !IsChatClosed || ThreadFrom(e) is not { } thread)
            return;

        if (Vm?.IsSelectionMode == true)
            ToggleSelectionSafely(thread);
        else
            _ = OpenChatSafely(thread);
    }

    private void OnThreadsHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || _pressInBackEdge || _animating || _reorder.IsBusy || !IsChatClosed || Vm == null || ThreadFrom(e) is not { } thread)
            return;

        // Avalonia cancels a started hold once the finger drifts 4 px, then reports the release, still inside the
        // touch tap area, as a tap: that toggled the row just selected back off and left selection mode.
        _holdFired = true;

        // A pinned row can be dragged from here: whether the hold selects it waits for the finger to say.
        if (thread.IsPinned && Vm.Threads.IndexOf(thread) is var index and >= 0)
            _reorder.Arm(index);

        if (!Vm.IsSelectionMode)
        {
            _selectedByHold = thread.IsPinned;
            Vm.EnterSelectionMode(thread);
        }
        else if (thread.IsPinned)
        {
            _toggleOnRelease = thread;
        }
        else
        {
            ToggleSelectionSafely(thread);
        }
    }

    private void OnThreadsReleased(object? sender, PointerReleasedEventArgs e)
    {
        var dragged = _reorder.OnReleased();
        var toggle = _toggleOnRelease;
        _toggleOnRelease = null;

        if (dragged)
        {
            // The selection was only the hold that lifted the row.
            if (_selectedByHold)
                Vm?.ExitSelectionMode();
        }
        else if (toggle is not null)
        {
            ToggleSelectionSafely(toggle);
        }

        _selectedByHold = false;
    }

    private void ToggleSelectionSafely(ThreadItem thread)
    {
        var now = Environment.TickCount64;
        if (thread.ThreadId == _lastTappedThreadId && now - _lastTappedThreadTick < 250)
            return;

        _lastTappedThreadTick = now;
        _lastTappedThreadId = thread.ThreadId;

        Vm?.ToggleThreadSelection(thread);
    }

    private Task OpenChatSafely(ThreadItem thread, string? searchText = null, long focusMessageId = 0)
    {
        var now = Environment.TickCount64;
        if (thread.ThreadId == _lastTappedThreadId && now - _lastTappedThreadTick < 300)
            return Task.CompletedTask;

        _lastTappedThreadTick = now;
        _lastTappedThreadId = thread.ThreadId;

        var wasUnread = thread.IsUnread;
        // Captured before MarkAsRead zeroes it: the fetch widens its first page to cover every
        // unread message so the divider lands before the first one.
        var unreadCount = thread.Count;
        if (wasUnread)
            thread.MarkAsRead();

        return OpenChatAsync(thread, wasUnread, unreadCount, searchText: searchText, focusMessageId: focusMessageId);
    }

    // ---- Notification launch --------------------------------------------------------------------

    // Posted, not run inline: it is raised from inside the activity's OnResume, and the open has to start after that returns.
    private void OnChatLaunchRequested() =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (BelongsToCurrentView)
                _ = OpenRequestedChatAsync();
        });

    // The requests are static events, and a page of an activity that was replaced can still be subscribed: only the
    // page of the view that is on screen may take a request, or it would be answered in a window nobody sees.
    private bool BelongsToCurrentView =>
        MainView.Current is { } current && ReferenceEquals(this.FindAncestorOfType<MainView>(), current);

    /// <summary>Opens the conversation a tapped notification asked for.</summary>
    private async Task OpenRequestedChatAsync()
    {
        var request = ChatLaunchRequests.Take();
        if (request is null)
            return;

        try
        {
            _photoViewer?.Park();
            if (!IsProfileClosed)
                ParkProfileOverlay();

            if (!IsChatClosed)
            {
                if (ChatOverlay.Vm?.Thread.ThreadId == request.ThreadId)
                    return;

                await CloseChatAsync();
            }

            if (!IsSearchClosed)
                ParkSearchOverlay();

            // Building the chat view is the slow part; the messages are being read meanwhile.
            _ = ChatOverlay;

            int unread;
            try
            {
                unread = await request.Prepared;
            }
            catch (Exception)
            {
                unread = 0;
            }

            var thread = FindThread(request.ThreadId)
                         ?? ThreadItem.ForConversation(request.ThreadId, request.SubId, request.Name, request.Address);
            thread.Count = unread;
            thread.IsUnread = unread > 0;

            var wasUnread = thread.IsUnread;
            if (wasUnread)
                thread.MarkAsRead();
            await OpenChatAsync(thread, wasUnread, unread, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open notified chat failed: {ex}");
        }
        finally
        {
            RevealInbox();
        }
    }

    /// <summary>Ends the cold-start hold (see the constructor); harmless when nothing was held.</summary>
    private void RevealInbox()
    {
        if (IsChatClosed && IsShareClosed && IsSearchClosed && IsComposeClosed && IsProfileClosed && !_archiveOpen && !_animating)
            UncoverInbox();
    }

    private ThreadItem? FindThread(long threadId) =>
        Vm?.Threads.FirstOrDefault(t => t.ThreadId == threadId)
        ?? Vm?.ArchivedThreads.FirstOrDefault(t => t.ThreadId == threadId);

    // ---- Other apps -----------------------------------------------------------------------------

    private void OnExternalSendRequested() =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (BelongsToCurrentView)
                _ = OpenExternalAsync();
        });

    /// <summary>Does what another app asked for: a conversation with a number, or a place to send a shared text.</summary>
    private async Task OpenExternalAsync()
    {
        var request = ExternalSendRequests.Take();
        if (request is null)
        {
            // The inbox is held back while a request is pending (see the constructor); one taken elsewhere must not leave it blank.
            RevealInbox();
            return;
        }

        try
        {
            if (request is { HasAddress: false, Photos: null, Text: { Length: > 0 } place }
                && PlaceRequest.IsPlace(place) && await AddPlaceAsync(place))
                return;

            await DismissForExternalAsync();

            if (request.HasAddress)
            {
                var sim = await ResolveExternalSimAsync(request);
                await OpenConversationAsync(request.Address!, request.Text, sim, request.Photos);
            }
            else if (!string.IsNullOrEmpty(request.Text) || request.Photos is not null)
                await OpenShareAsync(request.Text, request.Photos);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open external request failed: {ex}");
        }
        finally
        {
            RevealInbox();
        }
    }

    // A chat sent the user to the map app a moment ago: what comes back belongs in its box, without asking where to.
    private async Task<bool> AddPlaceAsync(string text)
    {
        var asker = LocationShare.TakeAsker();
        if (asker <= 0)
            return false;

        if (!IsChatClosed && _chatOverlay?.Vm is { } open && open.Thread.ThreadId == asker)
        {
            AddToDraft(open, text);
            return true;
        }

        if (Vm is { } inbox)
            await inbox.EnsureCachedInboxAsync();
        if (FindThread(asker) is not { } thread)
            return false;

        await DismissForExternalAsync();
        await OpenThreadWithTextAsync(thread, text);
        return true;
    }

    private static void AddToDraft(ChatViewModel chat, string text) =>
        chat.Draft = string.IsNullOrEmpty(chat.Draft) ? text : chat.Draft + "\n" + text;

    // Whatever is open gives way, so the request is not answered underneath it.
    private async Task DismissForExternalAsync()
    {
        CloseSelectBox();
        if (Vm?.IsSelectionMode == true)
            Vm.ExitSelectionMode();

        _photoViewer?.Park();
        if (!IsProfileClosed)
            ParkProfileOverlay();
        if (!IsChatClosed)
            await CloseChatAsync();
        if (!IsSearchClosed)
            ParkSearchOverlay();
        if (!IsComposeClosed)
            ComposeOverlay.Park();
        if (!IsShareClosed)
            ParkShareOverlay();
        if (_archiveOpen)
            await CloseArchiveAsync();

        UncoverInbox();
    }

    private static async Task<SimCardInfo?> ResolveExternalSimAsync(ExternalSendRequest request)
    {
        if (SmsService is not { } sms
            || (request.SubId <= 0 && request.SlotIndex <= 0 && string.IsNullOrWhiteSpace(request.PhoneAccountId)))
            return null;

        try
        {
            var sims = await sms.GetActiveSimsAsync();
            if (sims.Count == 0)
                return null;

            if (request.SubId > 0)
            {
                if (sims.FirstOrDefault(s => s.SubId == request.SubId) is { } direct)
                    return direct;

                var slotMap = await sms.GetSimSlotMapAsync();
                if (slotMap.TryGetValue(request.SubId, out var mappedSlot)
                    && sims.FirstOrDefault(s => s.SlotIndex == mappedSlot) is { } mapped)
                    return mapped;
            }

            if (int.TryParse(request.PhoneAccountId, out var accountSubId) && accountSubId > 0)
            {
                if (sims.FirstOrDefault(s => s.SubId == accountSubId) is { } byAccount)
                    return byAccount;
            }

            if (request.SlotIndex > 0 && sims.FirstOrDefault(s => s.SlotIndex == request.SlotIndex) is { } bySlot)
                return bySlot;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Resolving external SIM hint failed: {ex}");
        }

        return null;
    }

    /// <summary>Opens the conversation with a number, with the text, if there is one, ready to send.</summary>
    private async Task OpenConversationAsync(
        string number, string? text, SimCardInfo? sim = null, IReadOnlyList<global::Android.Net.Uri>? photos = null)
    {
        // The names of the conversations come from the inbox; on a cold start it is not read yet.
        if (Vm is { } vm)
            await vm.EnsureCachedInboxAsync();

        var address = PhoneNumberNormalizer.ToSendAddress(number);
        var threadId = SmsService is null ? 0 : await SmsService.GetOrCreateThreadIdAsync(address);
        if (threadId <= 0)
        {
            await Dialogs.AlertAsync(string.Empty, Localization.LocalizationManager.Instance["Compose_OpenFailed"], "OK");
            return;
        }

        // A contact's "message" button hands over only the number. With no conversation yet the inbox has no name
        // for it, so it is looked up; PhoneLookup matches however the number is written in the address book.
        var thread = FindThread(threadId);
        if (thread is null)
        {
            var context = Platform.AppContext;
            var name = await Task.Run(() => ConversationReader.ReadContactName(context, address));
            thread = CreateNewThreadItem(threadId, new ComposeRecipient(address, name, sim));
        }

        await OpenThreadWithTextAsync(thread, text, sim, photos);
    }

    private async Task OpenThreadWithTextAsync(
        ThreadItem thread, string? text, SimCardInfo? sim = null, IReadOnlyList<global::Android.Net.Uri>? photos = null)
    {
        var wasUnread = thread.IsUnread;
        var unreadCount = thread.Count;
        if (wasUnread)
            thread.MarkAsRead();

        // Over the inbox that is still hidden behind a cold start, there is nothing to slide over.
        await OpenChatAsync(thread, wasUnread, unreadCount, sim: sim, animate: InboxLayer.IsVisible);

        if (_chatOverlay?.Vm is not { } chat || chat.Thread.ThreadId != thread.ThreadId)
            return;

        if (!string.IsNullOrEmpty(text))
            AddToDraft(chat, text);
        if (photos is null)
            return;

        if (chat.CanReply)
            _ = chat.AttachAsync(photos);
        else
            Toast.Show(Localization.LocalizationManager.Instance["Chat_NoReply"]);
    }

    private async Task OpenShareAsync(string? text, IReadOnlyList<global::Android.Net.Uri>? photos)
    {
        // On a cold start the conversations to pick from are not read yet.
        if (Vm is { } inbox)
            await inbox.EnsureCachedInboxAsync();

        if (_animating)
            return;
        _animating = true;
        try
        {
            _sharedText = text;
            _sharedPhotos = photos;
            var share = ShareOverlay;
            if (Vm != null)
                share.Initialize(Vm);
            share.Open(text);

            var distance = OverlayDistance;
            OverlayAnimator.SetTranslation(share, 0, distance);
            share.IsVisible = true;

            await OverlayAnimator.SettleAsync();
            await OverlayAnimator.SlideYAsync(share, distance, 0, OverlayAnimator.OpenDuration, decelerate: true);
            CoverInbox();
        }
        catch (InvalidOperationException)
        {
            OverlayAnimator.SetTranslation(ShareOverlay, 0, 0);
            ShareOverlay.IsVisible = true;
        }
        finally
        {
            _animating = false;
        }
    }

    private async Task CloseShareAsync()
    {
        if (_animating || IsShareClosed)
            return;
        _animating = true;
        try
        {
            ShareOverlay.Unfocus();
            UncoverInbox();
            await OverlayAnimator.SlideYAsync(ShareOverlay, 0, OverlayDistance, OverlayAnimator.CloseDuration, decelerate: false);
            ParkShareOverlay();
        }
        catch (InvalidOperationException)
        {
            ParkShareOverlay();
        }
        finally
        {
            _animating = false;
        }
    }

    private void ParkShareOverlay()
    {
        Park(ShareOverlay);
        ShareOverlay.ResetState();
    }

    private async void OnShareThreadChosen(object? sender, ThreadItem thread)
    {
        if (_animating || !IsChatClosed)
            return;

        try
        {
            ShareOverlay.Unfocus();
            await OpenThreadWithTextAsync(thread, _sharedText, photos: _sharedPhotos);

            // The chat is over the list; closing it returns to the inbox.
            if (!IsShareClosed && !IsChatClosed)
                ParkShareOverlay();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open shared chat failed: {ex}");
        }
    }

    private async void OnShareNumberChosen(object? sender, string number)
    {
        if (_animating || !IsChatClosed)
            return;

        try
        {
            ShareOverlay.Unfocus();
            await OpenConversationAsync(number, _sharedText, photos: _sharedPhotos);

            if (!IsShareClosed && !IsChatClosed)
                ParkShareOverlay();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open shared conversation failed: {ex}");
        }
    }

    // ---- Selection mode -------------------------------------------------------------------------

    private void OnExitSelectionModeTapped(object? sender, TappedEventArgs e)
    {
        CloseSelectBox();
        Vm?.ExitSelectionMode();
    }

    private async void OnDeleteSelectedThreadsTapped(object? sender, TappedEventArgs e)
    {
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        var loc = Localization.LocalizationManager.Instance;
        var count = Vm.SelectedCount;
        string title;
        string message;

        if (count == 1)
        {
            title = loc["Messages_DeleteSingleConfirmTitle"];
            message = loc["Messages_DeleteSingleConfirmMessage"];
        }
        else
        {
            title = string.Format(loc["Messages_DeleteMultipleConfirmTitle"], count);
            message = string.Format(loc["Messages_DeleteMultipleConfirmMessage"], count);
        }

        var confirmed = await Dialogs.AlertAsync(title, message, loc["Chat_DeleteConfirmButton"], loc["Chat_Cancel"]);
        if (confirmed)
            await Vm.DeleteSelectedThreadsAsync();
    }

    private async void OnArchiveSelectedThreadsTapped(object? sender, TappedEventArgs e)
    {
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        await Vm.ArchiveSelectedThreadsAsync();
    }

    private void OnThreeDotsTapped(object? sender, TappedEventArgs e)
    {
        var menus = Menus;
        UpdateSelectBoxItems(menus);
        if (MenuMotion.IsOpen(menus.SelectBoxOverlay))
            MenuMotion.Close(menus.SelectBoxOverlay);
        else
            MenuMotion.Open(menus.SelectBoxOverlay);
    }

    private void UpdateSelectBoxItems(InboxMenus menus)
    {
        // After "select all" the only thing on offer is marking as read.
        var all = Vm?.IsSelectAll ?? false;
        menus.PinItem.IsVisible = !all && (Vm?.AnySelectedNotPinned ?? false);
        menus.UnpinItem.IsVisible = !all && (Vm?.AnySelectedPinned ?? false);
        menus.FolderItem.IsVisible = !all;
        // Only what would change something: "mark as read" for a chat that is read already does nothing.
        menus.SelectAllItem.IsVisible = !all && (Vm?.AnyUnread ?? false);
        menus.MarkReadItem.IsVisible = all || (Vm?.AnySelectedUnread ?? false);
        menus.MarkUnreadItem.IsVisible = !all && (Vm?.AnySelectedRead ?? false);
        menus.MuteItem.IsVisible = !all && (Vm?.AnySelectedNotMuted ?? false);
        menus.UnmuteItem.IsVisible = !all && (Vm?.AnySelectedMuted ?? false);
    }

    // The menu stays open and shrinks to "mark as read", the one step left.
    private void OnSelectAllTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (Vm is not { IsSelectionMode: true } vm)
            return;

        vm.SelectAll();
        UpdateSelectBoxItems(Menus);
    }

    private InboxMenus? _menus;

    private InboxMenus Menus => _menus ??= CreateMenus();

    private InboxMenus CreateMenus()
    {
        var menus = new InboxMenus();
        menus.SelectBoxOverlay.Tapped += OnCloseSelectBoxTapped;
        menus.SelectBox.Tapped += OnSelectBoxTapEater;
        menus.SelectAllItem.Tapped += OnSelectAllTapped;
        menus.PinItem.Tapped += OnPinTapped;
        menus.UnpinItem.Tapped += OnUnpinTapped;
        menus.FolderItem.Tapped += OnAddToFolderTapped;
        menus.MarkReadItem.Tapped += OnMarkAsReadTapped;
        menus.MarkUnreadItem.Tapped += OnMarkAsUnreadTapped;
        menus.MuteItem.Tapped += OnMuteTapped;
        menus.UnmuteItem.Tapped += OnUnmuteTapped;
        menus.FolderMenuOverlay.Tapped += OnCloseFolderMenuTapped;
        menus.FolderMenu.Tapped += OnSelectBoxTapEater;
        menus.FolderMarkReadItem.Tapped += OnFolderMarkReadTapped;
        menus.FolderRenameItem.Tapped += OnFolderRenameTapped;
        menus.FolderDeleteItem.Tapped += OnFolderDeleteTapped;
        MenuHost.Children.Add(menus);
        return menus;
    }

    private bool IsSelectBoxOpen => _menus is { } menus && MenuMotion.IsOpen(menus.SelectBoxOverlay);

    private bool IsFolderMenuOpen => _menus is { } menus && MenuMotion.IsOpen(menus.FolderMenuOverlay);

    private void CloseSelectBox()
    {
        if (_menus is { } menus)
            MenuMotion.Close(menus.SelectBoxOverlay);
    }

    private void CloseFolderMenu()
    {
        if (_menus is { } menus)
            MenuMotion.Close(menus.FolderMenuOverlay);
    }

    private void OnCloseSelectBoxTapped(object? sender, TappedEventArgs e) => CloseSelectBox();

    private void OnSelectBoxTapEater(object? sender, TappedEventArgs e) => e.Handled = true;

    private async void OnPinTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        await Vm.PinSelectedAsync();
    }

    private async void OnUnpinTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        await Vm.UnpinSelectedAsync();
    }

    private async void OnMarkAsReadTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        await Vm.MarkSelectedAsReadAsync();
    }

    private async void OnMarkAsUnreadTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        await Vm.MarkSelectedAsUnreadAsync();
    }

    private async void OnMuteTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        if (await MuteDialogs.AskDurationMillisAsync() is { } untilMillis)
            await Vm.MuteSelectedAsync(untilMillis);
    }

    private async void OnUnmuteTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        await Vm.UnmuteSelectedAsync();
    }

    // ---- Folders --------------------------------------------------------------------------------

    // Releasing a finger that held a tab also reports a tap, which would open the folder just offered a menu.
    private bool _folderHoldFired;

    private void OnFolderPillPressed(object? sender, PointerPressedEventArgs e) => _folderHoldFired = false;

    private void OnFolderPillTapped(object? sender, TappedEventArgs e)
    {
        if (_folderHoldFired || (sender as Control)?.DataContext is not FolderPill pill)
            return;

        FolderScroll.Reveal((Control)sender!);
        Vm?.SelectFolder(pill.Id);
    }

    private FolderPill? _menuPill;

    // A long press on a tab opens its menu under the tabs; the actions that change many rows ask first.
    private void OnFolderPillHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || Vm is null || (sender as Control)?.DataContext is not FolderPill pill)
            return;

        _folderHoldFired = true;
        e.Handled = true;

        var folder = IPlatformApplication.Current?.Services.GetService<PreferencesFolderStore>()?.Find(pill.Id);
        _menuPill = pill;
        var menus = Menus;
        menus.FolderMenuTitle.Text = pill.Title;
        menus.FolderRenameItem.IsVisible = folder is { IsSmart: false };
        menus.FolderDeleteItem.IsVisible = folder is not null;
        MenuMotion.Open(menus.FolderMenuOverlay);
    }

    private void OnCloseFolderMenuTapped(object? sender, TappedEventArgs e) => CloseFolderMenu();

    private async void OnFolderMarkReadTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseFolderMenu();
        if (Vm is not { } vm || _menuPill is not { } pill)
            return;

        var loc = LocalizationManager.Instance;
        if (await Dialogs.AlertAsync(loc["Folder_MarkReadTitle"], string.Format(loc["Folder_MarkReadMessage"], pill.Title), loc["Folder_MarkRead"], loc["Chat_Cancel"]))
            vm.MarkFolderRead(pill.Id);
    }

    private async void OnFolderRenameTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseFolderMenu();
        var store = IPlatformApplication.Current?.Services.GetService<PreferencesFolderStore>();
        if (_menuPill is not { } pill || store?.Find(pill.Id) is not { IsSmart: false } folder)
            return;

        if (await FolderDialogs.AskNameAsync(LocalizationManager.Instance["Folder_Rename"], folder.Name) is { } name)
            store.Update(folder.Id, name, folder.IconKey);
    }

    private async void OnFolderDeleteTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseFolderMenu();
        var store = IPlatformApplication.Current?.Services.GetService<PreferencesFolderStore>();
        if (_menuPill is not { } pill || store?.Find(pill.Id) is not { } folder)
            return;

        var loc = LocalizationManager.Instance;
        if (await Dialogs.AlertAsync(loc["Folder_DeleteTitle"], loc["Folder_DeleteMessage"], loc["Folder_Delete"], loc["Chat_Cancel"], danger: true))
            store.Remove(folder.Id);
    }

    private void OnFolderSwitched()
    {
        _threadsScroll?.ScrollToHome();
        ThreadsList.Opacity = 1;
    }

    // The tabs scroll sideways on their own: a drag that starts on them must not open the archive.
    // In a chat, a drag on the message box moves the cursor, and the attach panel and what is attached have drags of their own. Over a photo it goes to the next one.
    public bool CanSwipeFrom(Visual? source) =>
        _photoViewer?.IsOpen == true ? false :
        !IsChatClosed ? source?.GetSelfAndVisualAncestors().Any(v => v is TextBox or AttachPanel or DragScroll) != true :
        source is null || !FolderScroll.IsVisible || (!ReferenceEquals(source, FolderScroll) && !FolderScroll.IsVisualAncestorOf(source));

    private async void OnAddToFolderTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        CloseSelectBox();
        if (Vm == null || Vm.SelectedCount == 0)
            return;

        var ids = Vm.SelectedThreads.Select(t => t.ThreadId).ToList();
        await FolderDialogs.PickFoldersAsync(ids);
        Vm.ExitSelectionMode();
    }

    // ---- Chat -----------------------------------------------------------------------------------

    private static readonly TimeSpan ChatOpenDuration = TimeSpan.FromMilliseconds(125);
    private static readonly TimeSpan ChatCloseDuration = TimeSpan.FromMilliseconds(110);
    private const double ChatScrimOpacity = 0.25;

    // Set while the inbox sits shifted and dimmed under an open chat.
    private bool _inboxShifted;

    // Only the bare inbox moves under a chat: the archive and the full overlays keep their place.
    private bool IsInboxUnderChat => !_archiveOpen && !HasFullOverlayUnderChat && InboxLayer.IsVisible;

    // How far the chat being swiped away has gone, 0 to 1; null while no finger is moving it.
    private double? _chatSwipe;

    /// <param name="from">How much of the chat covers the inbox: 0 none, 1 all of it.</param>
    private Task ShiftInboxAsync(double from, double to, TimeSpan duration)
    {
        var shifted = -PageWidth * InboxParallax;
        ChatScrim.IsVisible = true;
        return Task.WhenAll(
            OverlayAnimator.SlideXAsync(InboxLayer, shifted * from, shifted * to, duration, decelerate: true),
            OverlayAnimator.FadeAsync(ChatScrim, ChatScrimOpacity * from, ChatScrimOpacity * to, duration, decelerate: true));
    }

    private void ResetInboxShift()
    {
        if (!_inboxShifted)
            return;
        _inboxShifted = false;
        OverlayAnimator.SetTranslation(InboxLayer, 0, 0);
        ChatScrim.IsVisible = false;
        ChatScrim.Opacity = 0;
    }

    private double OverlayDistance =>
        MainView.Current is { Bounds.Height: > 0 } main ? main.Bounds.Height + 50 : 850;

    private void Park(Control overlay)
    {
        overlay.IsVisible = false;
        OverlayAnimator.SetTranslation(overlay, 0, OverlayAnimator.ParkedDistance);
    }

    /// <param name="searchText">Opens the chat with its search already running for this text (a result tapped in the main search).</param>
    /// <param name="focusMessageId">The match the search starts on.</param>
    private async Task OpenChatAsync(
        ThreadItem thread, bool wasUnread = false, int unreadCount = 0, SimCardInfo? sim = null, bool animate = true,
        string? searchText = null, long focusMessageId = 0)
    {
        if (_animating)
            return;
        _animating = true;
        try
        {
            EndWarm(ChatOverlay);

            // Yield SQLite to the opening chat immediately: stop list warm-up
            // queries so page 1 + its history prefetch run uncontended.
            ChatViewModel.CancelPreload();

            // An uncached chat is reset to its skeleton and its page is read on a worker thread meanwhile.
            var chat = ChatOverlay;
            var cached = chat.PrepareForTransition(thread);
            if (sim is not null)
                chat.Vm?.ChooseSim(sim.SlotIndex, sim.SubId);
            var width = PageWidth;
            OverlayAnimator.SetTranslation(chat, animate ? width : 0, 0);
            chat.IsVisible = true;
            ChatPresence.ChatOpened(thread.ThreadId);

            var fetchTask = cached is null ? chat.FetchMessagesAsync(thread, unreadHint: unreadCount) : null;

            // A cached page is bound while the chat is still off screen: it is there from the first frame of the slide
            // (no skeleton) and the layout it costs is not part of the animation.
            if (cached is not null)
                chat.ApplyMessages(cached);

            if (animate)
            {
                await OverlayAnimator.SettleAsync();
                var shiftInbox = IsInboxUnderChat;
                _inboxShifted |= shiftInbox;
                await Task.WhenAll(
                    OverlayAnimator.SlideXAsync(chat, width, 0, ChatOpenDuration, decelerate: true),
                    shiftInbox ? ShiftInboxAsync(0, 1, ChatOpenDuration) : Task.CompletedTask);
            }

            CoverInbox();

            // A page that had to be read is bound once the chat has arrived: binding during the slide takes UI-thread
            // time away from its frames.
            if (fetchTask is not null)
            {
                var preparedData = await fetchTask;
                if (preparedData is not null)
                    chat.ApplyMessages(preparedData);
                else
                    chat.HideSkeleton();
            }

            // Last, so the jump to the match is not undone by the chat settling at its bottom.
            if (!string.IsNullOrWhiteSpace(searchText))
                chat.OpenSearch(searchText, focusMessageId);

            if (wasUnread)
            {
                var smsService = SmsService;
                _ = Task.Run(async () =>
                {
                    if (smsService != null)
                        await smsService.MarkThreadAsReadAsync(thread.ThreadId);

                    // The cached page still carries the unread divider; reopening must not replay it.
                    ChatViewModel.EvictCache(thread.ThreadId);
                });
            }
        }
        catch (InvalidOperationException)
        {
            OverlayAnimator.SetTranslation(ChatOverlay, 0, 0);
            ChatOverlay.IsVisible = true;
        }
        finally
        {
            _animating = false;
        }
    }

    private bool HasFullOverlayUnderChat => !IsSearchClosed || !IsComposeClosed || !IsShareClosed;

    private Task CloseChatAsync() => CloseChatAsync(ChatCloseDuration);

    private async Task CloseChatAsync(TimeSpan duration)
    {
        if (_animating)
            return;
        _animating = true;
        var from = _chatSwipe ?? 0;
        _chatSwipe = null;
        try
        {
            await ChatOverlay.Close();
            if (!HasFullOverlayUnderChat)
                UncoverInbox();

            await Task.WhenAll(
                OverlayAnimator.SlideXAsync(ChatOverlay, PageWidth * from, PageWidth, duration, decelerate: true),
                _inboxShifted && InboxLayer.IsVisible ? ShiftInboxAsync(1 - from, 0, duration) : Task.CompletedTask);
            ParkChatOverlay();

            // Replies sent, messages read or deleted inside the chat are not in the list yet.
            // Opening the chat stopped the reading ahead of the others.
            if (Vm != null)
            {
                _ = Vm.LoadThreadsAsync();
                Vm.StartChatPreload();
            }
        }
        catch (InvalidOperationException)
        {
            ParkChatOverlay();
            if (!HasFullOverlayUnderChat)
                UncoverInbox();
        }
        finally
        {
            _animating = false;
        }
    }

    // ---- Swiping the chat away: it follows the finger off the screen, over the page it was opened from ----

    private void StartChatSwipe()
    {
        ChatOverlay.ReleaseInputFocus();
        if (!HasFullOverlayUnderChat)
            UncoverInbox();

        // A chat opened without a slide (from a notification) has not shifted the inbox yet.
        _inboxShifted |= IsInboxUnderChat;
        ChatScrim.IsVisible = _inboxShifted;
        MoveChatSwipe(0);
    }

    private void MoveChatSwipe(double progress)
    {
        _chatSwipe = progress;
        OverlayAnimator.SetTranslation(ChatOverlay, PageWidth * progress, 0);
        if (!_inboxShifted)
            return;

        OverlayAnimator.SetTranslation(InboxLayer, -PageWidth * InboxParallax * (1 - progress), 0);
        OverlayAnimator.SetOpacity(ChatScrim, ChatScrimOpacity * (1 - progress));
    }

    private async Task EndChatSwipeAsync(double progress, double velocity, bool cancelled)
    {
        var close = !cancelled && PageSwipeRule.Commits(progress * PageWidth, velocity, PageWidth);
        var duration = SettleDuration(close ? 1 - progress : progress, velocity);
        MoveChatSwipe(progress);
        if (close)
        {
            await CloseChatAsync(duration);
            return;
        }

        _chatSwipe = null;
        _animating = true;
        try
        {
            await Task.WhenAll(
                OverlayAnimator.SlideXAsync(ChatOverlay, PageWidth * progress, 0, duration, decelerate: true),
                _inboxShifted ? ShiftInboxAsync(1 - progress, 1, duration) : Task.CompletedTask);
            CoverInbox();
        }
        finally
        {
            _animating = false;
        }
    }

    private void ParkChatOverlay()
    {
        ChatPresence.ChatClosed();
        Park(ChatOverlay);
        ResetInboxShift();
        ChatOverlay.ResetAfterClose();
    }

    // ---- Profile --------------------------------------------------------------------------------

    private async void OnChatProfileRequested()
    {
        try
        {
            if (_animating || IsChatClosed || !IsProfileClosed || ChatOverlay.Vm is null)
                return;

            await OpenProfileAsync(ChatOverlay.Vm.Thread);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open profile failed: {ex}");
        }
    }

    // A contact under a number selected in the chat: their conversation takes the place of this one.
    private async void OnChatConversationRequested(string number)
    {
        try
        {
            if (_animating || IsChatClosed)
                return;

            if (ChatOverlay.Vm?.Thread is { } open && PhoneNumberNormalizer.ToContactKey(number) == PhoneNumberNormalizer.ToLookupKey(open.Phone))
                return;

            await CloseChatAsync();
            await OpenConversationAsync(number, null);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Opening a selected contact's conversation failed: {ex}");
        }
    }

    private void OnChatPhotoRequested(IReadOnlyList<Gheychi.Core.Mms.MmsAttachment> photos, int index)
    {
        if (_animating || IsChatClosed || !IsProfileClosed)
            return;

        if (_photoViewer is null)
        {
            _photoViewer = new PhotoViewer { IsVisible = false, ZIndex = PhotoZIndex };
            Overlays.Children.Add(_photoViewer);
        }

        ChatOverlay.ReleaseInputFocus();
        _photoViewer.Open(photos, index);
    }

    // The chat menu lists the starred or spam messages of the chat: the profile page holds those lists.
    private async void OnChatSectionRequested(ProfileSection section)
    {
        try
        {
            if (_animating || IsChatClosed || !IsProfileClosed || ChatOverlay.Vm is null)
                return;

            await OpenProfileAsync(ChatOverlay.Vm.Thread, section);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open chat section failed: {ex}");
        }
    }

    private async void OnProfileMessageRequested(object? sender, StarredMessageItem item)
    {
        try
        {
            await CloseProfileAsync();
            await ChatOverlay.JumpToMessageAsync(item.Row, item.MessageId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Jump to starred message failed: {ex}");
        }
    }

    private async Task OpenProfileAsync(ThreadItem thread, ProfileSection? section = null)
    {
        if (_animating)
            return;
        _animating = true;
        try
        {
            EndWarm(ProfileOverlay);
            var profile = ProfileOverlay;
            ChatOverlay.ReleaseInputFocus();
            profile.Bind(thread, IsArchived(thread.ThreadId));
            if (section is { } direct)
                profile.ShowSection(direct);

            var distance = OverlayDistance;
            OverlayAnimator.SetTranslation(profile, 0, distance);
            profile.IsVisible = true;

            await OverlayAnimator.SettleAsync();
            await OverlayAnimator.SlideYAsync(profile, distance, 0, OverlayAnimator.OpenDuration, decelerate: true);
            profile.OnOpened();
        }
        catch (InvalidOperationException)
        {
            OverlayAnimator.SetTranslation(ProfileOverlay, 0, 0);
            ProfileOverlay.IsVisible = true;
        }
        finally
        {
            _animating = false;
        }
    }

    private async Task CloseProfileAsync()
    {
        if (_animating || IsProfileClosed)
            return;
        _animating = true;
        try
        {
            await OverlayAnimator.SlideYAsync(ProfileOverlay, 0, OverlayDistance, OverlayAnimator.CloseDuration, decelerate: false);
            ParkProfileOverlay();
        }
        catch (InvalidOperationException)
        {
            ParkProfileOverlay();
        }
        finally
        {
            _animating = false;
        }
    }

    private void ParkProfileOverlay()
    {
        Park(ProfileOverlay);
        ProfileOverlay.Reset();
    }

    private bool IsArchived(long threadId) => Vm?.ArchivedThreads.Any(t => t.ThreadId == threadId) == true;

    private async void OnProfileTextRequested(object? sender, EventArgs e)
    {
        try
        {
            await CloseProfileAsync();
            ChatOverlay.FocusMessageInput();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Profile text action failed: {ex}");
        }
    }

    private async void OnProfileSearchRequested(object? sender, EventArgs e)
    {
        try
        {
            await CloseProfileAsync();
            ChatOverlay.OpenSearch();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Profile search action failed: {ex}");
        }
    }

    private async void OnProfileArchiveRequested(object? sender, bool archive)
    {
        try
        {
            if (Vm is null || ChatOverlay.Vm?.Thread is not { } thread)
                return;

            if (archive)
                await Vm.ArchiveThreadAsync(thread);
            else
                await Vm.UnarchiveThreadsAsync([thread]);

            // The conversation is no longer where the user opened it from: back to the inbox.
            await CloseProfileAsync();
            await CloseChatAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Profile archive action failed: {ex}");
        }
    }

    // ---- Search ---------------------------------------------------------------------------------

    private async void OnSearchBarTapped(object? sender, TappedEventArgs e)
    {
        if (_animating || !IsChatClosed || Vm?.IsSelectionMode == true)
            return;

        await OpenSearchAsync();
    }

    private async Task OpenSearchAsync()
    {
        if (_animating)
            return;
        _animating = true;
        try
        {
            // The overlay keeps its view model: a new one per open re-bound the whole screen (every list
            // and binding) and re-read the recent searches and SIMs right before the slide. Park clears it.
            EndWarm(SearchOverlay);
            var search = SearchOverlay;
            search.Initialize();
            var distance = OverlayDistance;
            OverlayAnimator.SetTranslation(search, 0, distance);
            search.IsVisible = true;

            await OverlayAnimator.SettleAsync();
            await OverlayAnimator.SlideYAsync(search, distance, 0, OverlayAnimator.OpenDuration, decelerate: true);
            CoverInbox();
            search.FocusSearchInput();
        }
        catch (InvalidOperationException)
        {
            OverlayAnimator.SetTranslation(SearchOverlay, 0, 0);
            SearchOverlay.IsVisible = true;
        }
        finally
        {
            _animating = false;
        }
    }

    private async Task CloseSearchAsync()
    {
        if (_animating)
            return;
        _animating = true;
        try
        {
            // The overlay leaves with what it shows; it is cleared once it is out of sight.
            SearchOverlay.UnfocusSearchInput();
            UncoverInbox();

            await OverlayAnimator.SlideYAsync(SearchOverlay, 0, OverlayDistance, OverlayAnimator.CloseDuration, decelerate: false);
            ParkSearchOverlay();
        }
        catch (InvalidOperationException)
        {
            ParkSearchOverlay();
            UncoverInbox();
        }
        finally
        {
            _animating = false;
        }
    }

    private void ParkSearchOverlay()
    {
        Park(SearchOverlay);
        SearchOverlay.Reset();
    }

    private void OnCloseSearchRequested(object? sender, EventArgs e) => _ = CloseSearchAsync();

    private async void OnSearchResultTapped(object? sender, SearchResultItem item)
    {
        if (_animating || !IsChatClosed)
            return;

        var thread = Vm?.Threads.FirstOrDefault(t => t.ThreadId == item.ThreadId);
        if (thread == null)
        {
            thread = new ThreadItem
            {
                ThreadId = item.ThreadId,
                SubId = item.SubId,
                Name = item.DisplayName,
                Address = item.Address,
                Initials = item.Initials,
                IconFile = ThreadItem.DetectIcon(item.DisplayName, item.Address),
                Count = item.IsUnread ? 1 : 0,
                TotalCount = item.TotalMatches,
                Time = item.Time,
                Preview = item.SnippetRuns.FirstOrDefault()?.Text ?? string.Empty,
                IsUnread = item.IsUnread
            };
        }

        // The chat slides in over the results; search stays open underneath so going back returns
        // to the preserved search query and results.
        SearchOverlay.UnfocusSearchInput();

        // A result that matched the message text opens its chat with the same search running, on that message,
        // so the reader sees every other match in context. A result that matched only the name just opens the chat.
        var matchedText = item.MessageId > 0 && !string.IsNullOrWhiteSpace(item.QueryText);
        try
        {
            await OpenChatSafely(thread, matchedText ? item.QueryText : null, matchedText ? item.MessageId : 0);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open chat from search failed: {ex}");
        }
    }

    // ---- Compose --------------------------------------------------------------------------------

    private async void OnComposeTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (_animating || !IsChatClosed || !IsSearchClosed || !IsComposeClosed || Vm?.IsSelectionMode == true)
                return;

            await OpenComposeAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open compose failed: {ex}");
        }
    }

    private async Task OpenComposeAsync()
    {
        if (_animating)
            return;
        _animating = true;
        try
        {
            EndWarm(ComposeOverlay);
            var compose = ComposeOverlay;
            var distance = OverlayDistance;
            compose.PrepareForOpen(BuildRecentRows(), distance);
            compose.IsVisible = true;

            await OverlayAnimator.SettleAsync();
            await compose.SlideAsync(open: true, distance);
            CoverInbox();
            compose.OnOpened();
        }
        catch (InvalidOperationException)
        {
            OverlayAnimator.SetTranslation(ComposeOverlay, 0, 0);
            ComposeOverlay.IsVisible = true;
        }
        finally
        {
            _animating = false;
        }
    }

    private async Task CloseComposeAsync()
    {
        if (_animating || IsComposeClosed)
            return;
        _animating = true;
        try
        {
            var compose = ComposeOverlay;
            compose.PrepareForClose();
            UncoverInbox();

            await compose.SlideAsync(open: false, OverlayDistance);
            compose.Park();
        }
        catch (InvalidOperationException)
        {
            ComposeOverlay.Park();
            UncoverInbox();
        }
        finally
        {
            _animating = false;
        }
    }

    // The newest conversations with real phone numbers (not banks, not operator shortcodes): the people
    // most likely to be messaged again, offered above the address book.
    private List<ComposeRow> BuildRecentRows()
    {
        var rows = new List<ComposeRow>(RecentSuggestionCount);
        if (Vm is null)
            return rows;

        foreach (var thread in Vm.Threads)
        {
            var address = PhoneNumberNormalizer.ToSendAddress(thread.Phone);
            if (!ContactListBuilder.IsPersonalNumber(address) || rows.Any(r => r.Address == address))
                continue;

            var named = !string.Equals(thread.Name, thread.Phone, StringComparison.Ordinal);
            rows.Add(new ComposeRow
            {
                Kind = ComposeRowKind.Contact,
                Name = thread.Name,
                ContactName = named ? thread.Name : null,
                Address = address,
                Initials = named ? thread.Initials : string.Empty,
                Subtitle = named ? thread.Phone : string.Empty
            });

            if (rows.Count == RecentSuggestionCount)
                break;
        }

        return rows;
    }

    private async void OnComposeRecipientChosen(object? sender, ComposeRecipient recipient)
    {
        if (_composeBusy || _animating || !IsChatClosed)
            return;
        _composeBusy = true;
        try
        {
            // The keyboard starts hiding while the conversation is looked up.
            ComposeOverlay.PrepareForClose();

            var address = PhoneNumberNormalizer.ToSendAddress(recipient.Address);
            var threadId = SmsService is null ? 0 : await SmsService.GetOrCreateThreadIdAsync(address);
            if (threadId <= 0)
            {
                await Dialogs.AlertAsync(string.Empty, Localization.LocalizationManager.Instance["Compose_OpenFailed"], "OK");
                return;
            }

            // An existing conversation (inbox or archive) keeps its name, unread state and SIM.
            var thread = Vm?.Threads.FirstOrDefault(t => t.ThreadId == threadId)
                         ?? Vm?.ArchivedThreads.FirstOrDefault(t => t.ThreadId == threadId)
                         ?? CreateNewThreadItem(threadId, recipient);

            var wasUnread = thread.IsUnread;
            var unreadCount = thread.Count;
            if (wasUnread)
                thread.MarkAsRead();

            await OpenChatAsync(thread, wasUnread, unreadCount, recipient.Sim);

            // The chat now covers the compose screen; closing it returns to the inbox.
            ComposeOverlay.Park();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Open conversation failed: {ex}");
        }
        finally
        {
            _composeBusy = false;
        }
    }

    private static ThreadItem CreateNewThreadItem(long threadId, ComposeRecipient recipient)
    {
        var phone = PhoneNumberNormalizer.FormatDisplay(recipient.Address);
        var name = string.IsNullOrWhiteSpace(recipient.ContactName) ? phone : recipient.ContactName;
        return new ThreadItem
        {
            ThreadId = threadId,
            Name = name,
            Address = recipient.Address,
            Initials = ThreadItem.GenerateInitials(name),
            IconFile = ThreadItem.DetectIcon(name, recipient.Address),
            Time = string.Empty,
            Preview = string.Empty
        };
    }

    // ---- Archive --------------------------------------------------------------------------------

    private void OnArchiveBackRequested(object? sender, EventArgs e) => _ = CloseArchiveAsync();

    private void OnArchiveThreadOpened(object? sender, ThreadItem thread)
    {
        if (_animating || !IsChatClosed)
            return;

        _ = OpenChatSafely(thread);
    }

    // Finger direction that opens the archive: toward the leading edge's opposite side, so the
    // archive page sits past the trailing edge and mirrors in right-to-left languages.
    // MainView is mirrored in right-to-left languages, so pointer positions and translations are already in mirrored
    // coordinates and the sign is the same in every language.
    private const int OpenSwipeSign = -1;

    private double PageWidth => Bounds.Width > 0 ? Bounds.Width : 360;

    public int AllowedSwipeSign
    {
        get
        {
            if (!IsChatClosed)
                return !_animating && IsProfileClosed && ChatOverlay.CanSwipeAway ? -OpenSwipeSign : 0;

            if (_animating || _reorder.IsBusy || !IsSearchClosed || !IsComposeClosed || !IsShareClosed || IsSelectBoxOpen || IsFolderMenuOpen || Vm?.IsSelectionMode == true
                || IsDefaultAppGateShown)
                return 0;

            if (_archiveOpen)
                return _archiveOverlay?.IsSelectionMode == true ? 0 : -OpenSwipeSign;

            return OpenSwipeSign;
        }
    }

    public void OnSwipeStarted()
    {
        if (!IsChatClosed)
        {
            StartChatSwipe();
            return;
        }

        _swipeDragging = true;
        EndWarm(ArchiveOverlay);
        var archive = ArchiveOverlay;
        if (Vm != null)
            archive.Initialize(Vm);
        archive.IsHitTestVisible = false;
        SetArchiveProgress(_archiveOpen ? 1 : 0);
        archive.IsVisible = true;
    }

    public void OnSwipeMoved(double offsetDp)
    {
        if (_chatSwipe is not null)
            MoveChatSwipe(ChatProgressFor(offsetDp));

        if (!_swipeDragging)
            return;

        SetArchiveProgress(ProgressFor(offsetDp));
    }

    public void OnSwipeEnded(double offsetDp, double velocityDpPerSecond, bool cancelled)
    {
        if (_chatSwipe is not null)
            _ = EndChatSwipeAsync(ChatProgressFor(offsetDp), velocityDpPerSecond * -OpenSwipeSign, cancelled);

        if (!_swipeDragging)
            return;
        _swipeDragging = false;

        var wasOpen = _archiveOpen;
        var progress = ProgressFor(offsetDp);

        // Positive when the finger is moving the way the current gesture is heading.
        var heading = wasOpen ? -OpenSwipeSign : OpenSwipeSign;
        var toward = velocityDpPerSecond * heading;

        var travel = PageWidth * (wasOpen ? 1 - progress : progress);
        var open = !cancelled && PageSwipeRule.Commits(travel, toward, PageWidth) ? !wasOpen : wasOpen;

        _ = SettleArchiveAsync(open, progress, Math.Abs(velocityDpPerSecond));
    }

    private double ChatProgressFor(double offsetDp) => Math.Clamp(offsetDp * -OpenSwipeSign / PageWidth, 0, 1);

    /// <summary>Time for the rest of the way after the finger lets go, at the finger's speed within limits.</summary>
    private TimeSpan SettleDuration(double remaining, double velocity) =>
        TimeSpan.FromMilliseconds(Math.Clamp(remaining * PageWidth / Math.Max(Math.Abs(velocity), 1100) * 1000, 110, 220));

    private double ProgressFor(double offsetDp)
    {
        var width = PageWidth;
        if (_archiveOpen)
            return 1 - Math.Clamp(offsetDp * -OpenSwipeSign / width, 0, 1);

        return Math.Clamp(offsetDp * OpenSwipeSign / width, 0, 1);
    }

    private void SetArchiveProgress(double progress)
    {
        var width = PageWidth;
        OverlayAnimator.SetTranslation(ArchiveOverlay, -OpenSwipeSign * width * (1 - progress), 0);
        OverlayAnimator.SetTranslation(InboxLayer, OpenSwipeSign * width * InboxParallax * progress, 0);
    }

    private async Task SettleArchiveAsync(bool open, double fromProgress, double velocity)
    {
        if (_animating)
        {
            // Something else is animating (a chat opened from a notification): put the drag back where it began.
            SetArchiveProgress(_archiveOpen ? 1 : 0);
            ArchiveOverlay.IsHitTestVisible = true;
            if (!_archiveOpen)
                Park(ArchiveOverlay);
            return;
        }
        _animating = true;
        try
        {
            var width = PageWidth;
            var targetProgress = open ? 1.0 : 0.0;
            var duration = SettleDuration(Math.Abs(targetProgress - fromProgress), velocity);

            if (!open)
                ArchiveOverlay.IsHitTestVisible = false;

            // Both pages move with the same easing, as they do under the finger.
            var archiveFrom = -OpenSwipeSign * width * (1 - fromProgress);
            var archiveTo = -OpenSwipeSign * width * (1 - targetProgress);
            var inboxFrom = OpenSwipeSign * width * InboxParallax * fromProgress;
            var inboxTo = OpenSwipeSign * width * InboxParallax * targetProgress;
            await Task.WhenAll(
                OverlayAnimator.SlideXAsync(ArchiveOverlay, archiveFrom, archiveTo, duration, decelerate: true),
                OverlayAnimator.SlideXAsync(InboxLayer, inboxFrom, inboxTo, duration, decelerate: true));

            _archiveOpen = open;
            if (open)
            {
                ArchiveOverlay.IsHitTestVisible = true;
            }
            else
            {
                ArchiveOverlay.ResetState();
                if (!_swipeDragging)
                    Park(ArchiveOverlay);
                ArchiveOverlay.IsHitTestVisible = true;
            }
        }
        catch (InvalidOperationException)
        {
            _archiveOpen = open;
            SetArchiveProgress(open ? 1 : 0);
            ArchiveOverlay.IsHitTestVisible = true;
        }
        finally
        {
            _animating = false;
        }
    }

    private async Task CloseArchiveAsync()
    {
        if (!_archiveOpen)
            return;

        // Same bookkeeping as a swipe that ends on the closed side.
        _swipeDragging = false;
        await SettleArchiveAsync(false, 1, 0);
    }

    private void OnSpamButtonTapped(object? sender, TappedEventArgs e) => Ui.MainView.Current?.ShowSpam();

    private void OnSettingsButtonTapped(object? sender, TappedEventArgs e) => Ui.MainView.Current?.ShowSettings();

    /// <summary>The dot on the settings button: an update is waiting.</summary>
    public void SetSettingsBadge(bool visible) => SettingsBadge.IsVisible = visible;

    /// <summary>The yellow dot on the scissors: spam came in since the Spam page was last open.</summary>
    public void SetSpamBadge(bool visible) => SpamBadge.IsVisible = visible;

    // ---- Back -----------------------------------------------------------------------------------

    /// <returns>True when the back press was used up by an open overlay, menu or selection.</returns>
    public bool HandleBack()
    {
        if (_photoViewer?.Close() == true)
            return true;

        if (!IsProfileClosed)
        {
            if (_spamPopup?.HandleBack() == true)
                return true;

            if (_profileOverlay?.HandleBack() != true)
                MainThread.BeginInvokeOnMainThread(async () => await CloseProfileAsync());
            return true;
        }

        if (_archiveOpen && IsChatClosed && IsSearchClosed && IsComposeClosed)
        {
            if (_archiveOverlay?.HandleBack() != true)
                MainThread.BeginInvokeOnMainThread(async () => await CloseArchiveAsync());
            return true;
        }

        if (IsSelectBoxOpen)
        {
            CloseSelectBox();
            return true;
        }

        if (!IsShareClosed && IsChatClosed)
        {
            if (_shareOverlay?.HandleBack() != true)
                MainThread.BeginInvokeOnMainThread(async () => await CloseShareAsync());
            return true;
        }

        if (!IsChatClosed)
        {
            if (!ChatOverlay.HandleBack())
                MainThread.BeginInvokeOnMainThread(async () => await CloseChatAsync());
            return true;
        }

        if (!IsSearchClosed)
        {
            if (!SearchOverlay.HandleBack())
                MainThread.BeginInvokeOnMainThread(async () => await CloseSearchAsync());
            return true;
        }

        if (!IsComposeClosed)
        {
            if (!ComposeOverlay.HandleBack())
                MainThread.BeginInvokeOnMainThread(async () => await CloseComposeAsync());
            return true;
        }

        if (Vm?.IsSelectionMode == true)
        {
            Vm.ExitSelectionMode();
            return true;
        }

        return false;
    }
}
