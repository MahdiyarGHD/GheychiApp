using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Gheychi.App.Gestures;
using Gheychi.App.Localization;
using Gheychi.App.Pages;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Platforms.Android.Receivers;
using Gheychi.App.Services;
using Gheychi.Core.Services;
using Gheychi.Core.Spam;
using Gheychi.Core.Updates;
using Gheychi.App.Theming;

namespace Gheychi.App.Ui;

/// <summary>
/// The whole window: the inbox, the Spam page and the Settings page (the last two are opened from the inbox's header), a
/// layer above them for the full-screen overlays (chat, search, compose...) and the soft keyboard and system bars. The
/// pages stay built across switches, and opening an overlay never relayouts the page beneath.
/// </summary>
public partial class MainView : UserControl
{
    private const int MessagesIndex = 0;
    private const int SpamIndex = 1;
    private const int SettingsIndex = 2;

    private readonly Control?[] _pages = new Control?[3];
    private int _selected = -1;
    private TopLevel? _topLevel;
    private double _safeBottom;
    private bool _detached;
    private bool _settingsBadge;
    private bool _spamBadge;
    private int _transition;

    // The page that opens is opaque and covers the inbox from the reading-direction end, while the inbox drifts a quarter
    // of the way under it.
    private const double ParallaxShare = 0.25;
    private static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan BackDuration = TimeSpan.FromMilliseconds(200);

    private HorizontalSwipeTracker? _swipe;
    private IPageSwipeClient? _swipeClient;
    private readonly Queue<(long Tick, double X)> _samples = new();

    public static MainView? Current { get; private set; }

    /// <summary>The layer full-screen overlays are added to; later children are above earlier ones (or use <c>ZIndex</c>).</summary>
    public Panel Overlays => OverlayHost;

    /// <summary>Done once the inbox shows what it had last time (or has nothing to show); done at once when another page opened first.</summary>
    public Task InboxPainted => (_pages[MessagesIndex] as MessagesPage)?.CachedInboxTried ?? Task.CompletedTask;

    public MainView()
    {
        StartupTiming.Mark("mainview.start");
        InitializeComponent();
        Current = this;
        // Insets are applied by ApplyInsets, which lets Root paint under the system bars.
        TopLevel.SetAutoSafeAreaPadding(this, false);
        FontFamily = AppFonts.Regular;
        FlowDirection = CultureService.GetFlowDirection();
        DispatcherTimer.RunOnce(MainActivity.UseAppBackground, TimeSpan.FromMilliseconds(800));

        // A tapped notification opens a chat or the spam tab; the request is kept until this view is up.
        Select(ChatLaunchRequests.HasPending || ExternalSendRequests.HasPending ? MessagesIndex : SpamTabRequests.Take() ? SpamIndex : MessagesIndex);

        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        StartupTiming.Mark("mainview.end");
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is null)
            return;

        var slop = (Platform.AppContext.Resources?.DisplayMetrics?.Density ?? 1) is var density and > 0
            ? (global::Android.Views.ViewConfiguration.Get(Platform.AppContext)?.ScaledTouchSlop ?? 24) / density
            : 8;
        _swipe = new HorizontalSwipeTracker(slop);

        _topLevel.BackRequested += OnBackRequested;
        // Until Avalonia's surface exists its scaling is a placeholder 1, and the bars' insets (pixels) were taken as
        // that many DIPs: a launch could keep a band of several times the bar height above and below the app.
        // The insets are read again once the real scaling is known, which happens before the first frame.
        _topLevel.ScalingChanged += OnScalingChanged;
        if (_topLevel.InsetsManager is { } insets)
        {
            // Edge to edge from Android 11: the window is then never resized for the keyboard, which redrew the whole
            // surface (a white flash) each time it opened. The keyboard's room is made by ApplyInsets instead.
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
                insets.DisplayEdgeToEdgePreference = true;

            // Below Android 15 the bars have a colour of their own, which would show against the other theme.
            insets.SystemBarColor = Color.Parse(ThemeState.IsDark ? "#121212" : "#F1F3F4");
            ColorSystemBars();
            insets.SafeAreaChanged += OnInsetsChanged;
        }
        if (_topLevel.InputPane is { } pane)
            pane.StateChanged += OnInsetsChanged;
        if (ContentView is { } content)
        {
            content.LayoutChange += OnContentLayoutChanged;
            if (content.ViewTreeObserver is { IsAlive: true } observer)
            {
                _globalLayoutListener ??= new GlobalLayoutListener(() => Dispatcher.UIThread.Post(ScheduleApplyInsets));
                observer.AddOnGlobalLayoutListener(_globalLayoutListener);
            }
        }
        ApplyInsets();

        ChatLaunchRequests.Requested += OnChatLaunchRequested;
        ExternalSendRequests.Requested += OnChatLaunchRequested;
        SpamTabRequests.Requested += OnSpamTabRequested;
        MainActivity.Resumed += OnAppResumed;
        SmsDeliverReceiver.SpamReceived += OnSpamArrived;
        // After the first frame: the badges build the update services (their HTTP clients) and read the database, and
        // nothing of that is on screen yet. Not RequestAnimationFrame: the first render it waits for comes before the
        // surface exists, so that ran in the middle of the launch.
        _ = MainActivity.FirstFrame.ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            if (_topLevel is null)
                return;

            SubscribeUpdates();
            OnAppResumed();
        }, DispatcherPriority.Background), TaskScheduler.Default);

        if (_detached)
        {
            _detached = false;
            if (_selected >= 0 && _pages[_selected] is { } shown)
                NotifyShown(shown);
        }
    }

    // The splash theme paints the bars in the phone's light or dark page colour; both take the page's.
    private static void ColorSystemBars()
    {
        if (Platform.CurrentActivity?.Window is not { } window)
            return;

        window.SetStatusBarColor(global::Android.Graphics.Color.ParseColor(ThemeState.IsDark ? "#121212" : "#F1F3F4"));
        window.SetNavigationBarColor(global::Android.Graphics.Color.ParseColor(ThemeState.IsDark ? "#121212" : "#F1F3F4"));
    }

    private void OnAppResumed()
    {
#if SELF_UPDATE
        // Runs on the first frame and on every return to the app, so a tapped update notification is seen either way.
        if (AboutScreenRequests.Take())
        {
            Select(SettingsIndex);
            (_pages[SettingsIndex] as SettingsPage)?.OpenAbout();
        }
#endif

        // At launch the activity resumes before the first frame; the call queued in OnAttachedToVisualTree does the rest.
        if (!MainActivity.FirstFrame.IsCompleted)
            return;

        _ = Services.UpdateAutoCheck.RunAsync();
        _ = UpdateSpamBadgeAsync();
        // The keyboard and the bars may have changed while the app was away without a callback reaching it.
        Dispatcher.UIThread.Post(ScheduleApplyInsets, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        ChatLaunchRequests.Requested -= OnChatLaunchRequested;
        ExternalSendRequests.Requested -= OnChatLaunchRequested;
        SpamTabRequests.Requested -= OnSpamTabRequested;
        MainActivity.Resumed -= OnAppResumed;
        SmsDeliverReceiver.SpamReceived -= OnSpamArrived;
        // The pages subscribe to static events while shown; an activity that is gone must not keep answering them.
        _detached = true;
        foreach (var page in _pages)
        {
            if (page is not null)
                NotifyHidden(page);
        }

        if (ContentView is { } content)
        {
            content.LayoutChange -= OnContentLayoutChanged;
            if (_globalLayoutListener is not null && content.ViewTreeObserver is { IsAlive: true } observer)
                observer.RemoveOnGlobalLayoutListener(_globalLayoutListener);
        }
        if (_topLevel is not null)
        {
            _topLevel.BackRequested -= OnBackRequested;
            _topLevel.ScalingChanged -= OnScalingChanged;
            if (_topLevel.InsetsManager is { } insets)
                insets.SafeAreaChanged -= OnInsetsChanged;
            if (_topLevel.InputPane is { } pane)
                pane.StateChanged -= OnInsetsChanged;
            _topLevel = null;
        }
    }

    public void SelectMessagesTab() => Select(MessagesIndex);

    public void ShowSpam() => Select(SpamIndex);

    /// <summary>The Spam tab with the history scan open on it.</summary>
    public void ShowSpamScan()
    {
        Select(SpamIndex);
        (_pages[SpamIndex] as SpamPage)?.OpenScan();
    }

    public void ShowSettings() => Select(SettingsIndex);

    private void OnChatLaunchRequested() => MainThread.BeginInvokeOnMainThread(() => Select(MessagesIndex));

    private void OnSpamTabRequested() => MainThread.BeginInvokeOnMainThread(() =>
    {
        if (SpamTabRequests.Take())
            Select(SpamIndex);
    });

    private void Select(int index)
    {
        if (index == _selected)
            return;

        var previous = _selected;
        _selected = index;

        // Leaving the Spam page counts as having seen what came in while it was open.
        if (previous == SpamIndex)
            SpamDigestPreferences.SeenAt = DateTime.Now;

        var page = _pages[index] ??= CreatePage(index);
        var old = previous >= 0 ? _pages[previous] : null;
        var forward = index != MessagesIndex;
        // The page that slides in starts invisible, or its first frame would show it in place.
        if (old is not null && forward)
            page.Opacity = 0;
        page.IsVisible = true;
        NotifyShown(page);
        if (old is not null)
        {
            NotifyHidden(old);
            _ = TransitionAsync(old, page, forward);
        }

        if (index == SpamIndex)
            SetSpamBadge(false);
        else if (previous == SpamIndex)
            _ = UpdateSpamBadgeAsync();

        if (previous < 0)
            _ = BuildOtherTabsAsync();
    }

    // Going out to Spam or Settings the new page slides over the inbox; coming back it slides off again. The window is
    // mirrored in Persian, so one sign does both languages. Run on the compositor.
    private async Task TransitionAsync(Control old, Control page, bool forward)
    {
        var token = ++_transition;
        try
        {
            var width = Math.Max(PageHost.Bounds.Width, 200);
            var parallax = width * ParallaxShare;
            if (forward)
            {
                await OverlayAnimator.SettleAsync();
                page.ZIndex = 1;
                old.ZIndex = 0;
                OverlayAnimator.SetTranslation(page, width, 0);
                page.Opacity = 1;
                await Task.WhenAll(
                    OverlayAnimator.SlideXAsync(page, width, 0, SlideDuration, decelerate: true),
                    OverlayAnimator.SlideXAsync(old, 0, -parallax, SlideDuration, decelerate: true));
            }
            else
            {
                old.ZIndex = 1;
                page.ZIndex = 0;
                OverlayAnimator.SetTranslation(page, -parallax, 0);
                await Task.WhenAll(
                    OverlayAnimator.SlideXAsync(old, 0, width, BackDuration, decelerate: false),
                    OverlayAnimator.SlideXAsync(page, -parallax, 0, BackDuration, decelerate: false));
            }
        }
        finally
        {
            // A switch made meanwhile has taken over: it puts everything away when it ends.
            if (token == _transition)
            {
                var shown = _selected >= 0 ? _pages[_selected] : null;
                foreach (var each in _pages)
                {
                    if (each is null)
                        continue;

                    if (!ReferenceEquals(each, shown))
                        each.IsVisible = false;
                    OverlayAnimator.SetTranslation(each, 0, 0);
                    each.Opacity = 1;
                    each.ZIndex = 0;
                }
            }
        }
    }

    private Control CreatePage(int index)
    {
        Control page = index switch
        {
            SpamIndex => CreateSpamPage(),
            SettingsIndex => new SettingsPage(),
            _ => new MessagesPage()
        };
        page.IsVisible = false;
        // Opaque, so a page sliding over another hides it instead of showing through.
        if (page is UserControl surface)
            surface.Background = Palette.Pick("#F1F3F4", "#121212");
        if (page is MessagesPage messages)
        {
            messages.SetSettingsBadge(_settingsBadge);
            messages.SetSpamBadge(_spamBadge);
        }
        PageHost.Children.Add(page);
        return page;
    }

    private SpamPage CreateSpamPage()
    {
        var spam = new SpamPage();
        spam.OpenSpamSettingsRequested += () =>
        {
            Select(SettingsIndex);
            (_pages[SettingsIndex] as SettingsPage)?.OpenSpamSettings();
        };
        return spam;
    }

    // Switching tabs only toggles visibility, so the first switch must not pay for building the page: the other tabs
    // are built once the inbox has drawn and is left alone.
    private async Task BuildOtherTabsAsync()
    {
        try
        {
            // Counted from the first frame: from the constructor, 600 ms ended inside the first render, and the Spam
            // page was built on the UI thread before the inbox was on screen.
            await MainActivity.FirstFrame;
            await Task.Delay(600);
            foreach (var index in (int[])[SpamIndex, SettingsIndex])
            {
                await UserActivity.WaitForIdleAsync();
                StartupTiming.Mark($"tab{index}.start");
                _pages[index] ??= CreatePage(index);
                StartupTiming.Mark($"tab{index}.end");
                await Task.Delay(300);
            }

            if (_pages[SettingsIndex] is SettingsPage settings)
                await settings.WarmScreensAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Building the other tabs failed: {ex}");
        }
    }

    private static void NotifyShown(Control page)
    {
        switch (page)
        {
            case MessagesPage messages:
                messages.OnShown();
                break;
            case SpamPage spam:
                spam.OnShown();
                break;
            case SettingsPage settings:
                settings.OnShown();
                break;
        }
    }

    private static void NotifyHidden(Control page)
    {
        switch (page)
        {
            case MessagesPage messages:
                messages.OnHidden();
                break;
            case SpamPage spam:
                spam.OnHidden();
                break;
            case SettingsPage settings:
                settings.OnHidden();
                break;
        }
    }

    // ---- Back ----------------------------------------------------------------------------------

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (Sheet.HandleBack())
        {
            e.Handled = true;
            return;
        }

        if (_selected < 0)
            return;

        var handled = _pages[_selected] switch
        {
            MessagesPage messages => messages.HandleBack(),
            SpamPage spam => spam.HandleBack(),
            SettingsPage settings => settings.HandleBack(),
            _ => false
        };

        // Back from the Spam or Settings page goes to the inbox, not out of the app.
        if (!handled && _selected != MessagesIndex)
        {
            Select(MessagesIndex);
            handled = true;
        }

        if (handled)
            e.Handled = true;
    }

    // ---- Keyboard and system bars --------------------------------------------------------------

    private GlobalLayoutListener? _globalLayoutListener;
    private int _insetSettleVersion;

    /// <summary>Re-reads system bars and keyboard insets immediately and after any in-flight IME animation settles.</summary>
    public void RefreshKeyboardInsets() => ScheduleApplyInsets();

    /// <summary>Current keyboard lift applied to the root layout, in DIPs.</summary>
    public double CurrentKeyboardHeight => Root.Padding.Bottom;

    private void OnInsetsChanged(object? sender, EventArgs e) => ScheduleApplyInsets();

    private void OnScalingChanged(object? sender, EventArgs e) => ApplyInsets();

    private global::Android.Views.View? ContentView =>
        Platform.CurrentActivity?.FindViewById(global::Android.Resource.Id.Content);

    private Thickness ViewOffset()
    {
        if (_topLevel is null || ContentView is not { Width: > 0, Height: > 0 } content || content.RootView is not { } window)
            return default;

        var at = new int[2];
        content.GetLocationInWindow(at);
        var scale = _topLevel.RenderScaling;
        if (scale <= 0)
            scale = 1;
        return new Thickness(
            at[0] / scale,
            at[1] / scale,
            (window.Width - at[0] - content.Width) / scale,
            (window.Height - at[1] - content.Height) / scale);
    }

    // Coming back to the app with the keyboard up, the pane can briefly report a rectangle that is not the keyboard (the
    // whole window, or one that starts at the top). Taken as the keyboard's room it left the page no height at all, with
    // only the tab bar showing at the top. The room is measured to the window's bottom edge, as the keyboard's rectangle
    // may stop short of it (the navigation bar); a genuinely full-screen bogus rect is rejected.
    private static double KeyboardHeight(Rect occluded, double windowHeight)
    {
        if (windowHeight <= 0 || occluded.Height <= 0)
            return 0;

        var height = windowHeight - occluded.Top;
        return height > 0 && height <= windowHeight * 0.85 ? height : 0;
    }

    private double ComputeKeyboardHeight(TopLevel topLevel, double viewBottomOffset)
    {
        var windowHeight = topLevel.Bounds.Height;
        if (windowHeight <= 0)
            return 0;

        // On Android 11+ (API 30+), WindowInsets.Type.Ime() on DecorView tracks keyboard open/close and dynamic height
        // changes (e.g. suggestion/clipboard toolbars) even when Avalonia's InputPane misses an update or reports 0.
        if (OperatingSystem.IsAndroidVersionAtLeast(30)
            && Platform.CurrentActivity?.Window?.DecorView?.RootWindowInsets is { } rootInsets)
        {
            var scale = topLevel.RenderScaling;
            if (scale <= 0)
                scale = 1;

            var imeVisible = rootInsets.IsVisible(global::Android.Views.WindowInsets.Type.Ime());
            var imeBottomPx = rootInsets.GetInsets(global::Android.Views.WindowInsets.Type.Ime()).Bottom;
            if (imeVisible && imeBottomPx > 0)
            {
                var adjusted = Math.Max(0, imeBottomPx / scale - viewBottomOffset);
                if (adjusted <= windowHeight * 0.85)
                    return adjusted;
            }
            else if (!imeVisible && imeBottomPx <= 0)
            {
                return 0;
            }
        }

        if (topLevel.InputPane is { State: InputPaneState.Open } pane)
            return KeyboardHeight(pane.OccludedRect, windowHeight);

        return 0;
    }

    private void OnContentLayoutChanged(object? sender, global::Android.Views.View.LayoutChangeEventArgs e) => ScheduleApplyInsets();

    private void ScheduleApplyInsets()
    {
        ApplyInsets();
        var version = ++_insetSettleVersion;
        DispatcherTimer.RunOnce(() =>
        {
            if (version == _insetSettleVersion)
                ApplyInsets();
        }, TimeSpan.FromMilliseconds(140));
    }

    private void ApplyInsets()
    {
        if (_topLevel is null)
            return;

        var safe = _topLevel.InsetsManager?.SafeAreaPadding ?? default;
        var offset = ViewOffset();
        // Right after the app restarts or when Android resizes ContentView for bars/IME, subtract whatever the view is already inset by.
        safe = new Thickness(
            Math.Max(0, safe.Left - offset.Left),
            Math.Max(0, safe.Top - offset.Top),
            Math.Max(0, safe.Right - offset.Right),
            Math.Max(0, safe.Bottom - offset.Bottom));

        var keyboard = ComputeKeyboardHeight(_topLevel, Math.Max(0, offset.Bottom));

        // The keyboard covers the navigation bar, so while it is up it alone sets the bottom edge.
        _safeBottom = keyboard > 0 ? 0 : safe.Bottom;
        var rootPadding = new Thickness(safe.Left, safe.Top, safe.Right, keyboard);
        var hostMargin = new Thickness(0, 0, 0, _safeBottom);
        if (Root.Padding != rootPadding)
            Root.Padding = rootPadding;
        if (PageHost.Margin != hostMargin)
            PageHost.Margin = hostMargin;
        if (OverlayHost.Margin != hostMargin)
            OverlayHost.Margin = hostMargin;
    }

    private sealed class GlobalLayoutListener(Action onLayout) : Java.Lang.Object, global::Android.Views.ViewTreeObserver.IOnGlobalLayoutListener
    {
        public void OnGlobalLayout() => onLayout();
    }

    // ---- Settings tab dot ----------------------------------------------------------------------

    private bool _subscribed;

    /// <summary>
    /// A dot on the Settings tab while a newer app version or spam model is waiting. The update itself is only offered
    /// inside Settings, which nobody opens to look for one.
    /// </summary>
    private void SubscribeUpdates()
    {
        if (_subscribed || IPlatformApplication.Current?.Services is not { } services)
            return;

        _subscribed = true;
#if SELF_UPDATE
        if (services.GetService<AppUpdates>() is { } app)
            app.Changed += (_, _) => _ = UpdateBadgeAsync();
#endif
        if (services.GetService<SpamModelUpdates>() is { } model)
            model.Changed += (_, _) => _ = UpdateBadgeAsync();
        _ = UpdateBadgeAsync();
    }

    private void OnSpamArrived(SpamMessage message) => _ = UpdateSpamBadgeAsync();

    private void SetSpamBadge(bool visible)
    {
        _spamBadge = visible;
        (_pages[MessagesIndex] as MessagesPage)?.SetSpamBadge(visible);
    }

    // The yellow dot on the scissors: spam came in since the Spam page was last open (the same moment the daily summary
    // takes as "seen"). Nothing to show while that page is the one on screen.
    private async Task UpdateSpamBadgeAsync()
    {
        try
        {
            if (IPlatformApplication.Current?.Services.GetService<ISpamMessageRepository>() is not { } repository)
                return;

            var seen = SpamDigestPreferences.SeenAt;
            var any = (await Task.Run(() => repository.GetAllAsync())).Any(m => m.ScanId == 0 && (seen is null || m.Timestamp > seen));
            MainThread.BeginInvokeOnMainThread(() => SetSpamBadge(any && _selected != SpamIndex));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Spam badge failed: {ex}");
        }
    }

    private async Task UpdateBadgeAsync()
    {
        try
        {
            var services = IPlatformApplication.Current?.Services;
#if SELF_UPDATE
            var app = services?.GetService<AppUpdates>()?.GetAvailable() is not null;
#else
            const bool app = false;
#endif
            var model = !app && services?.GetService<SpamModelUpdates>() is { } models
                && await Task.Run(() => models.GetAvailableAsync()) is not null;

            MainThread.BeginInvokeOnMainThread(() =>
            {
                _settingsBadge = app || model;
                (_pages[MessagesIndex] as MessagesPage)?.SetSettingsBadge(_settingsBadge);
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Settings badge failed: {ex}");
        }
    }

    // ---- Horizontal page swipe -----------------------------------------------------------------
    // Every touch passes here before the views do; a horizontal drag is handed to the active client, and the pointer is
    // captured so the list underneath drops the touch and both never react to the same drag.

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        UserActivity.Touched();
        EndSwipeTracking();
        if (Sheet.IsOpen || _swipe is null || PageSwipe.Client is not { } client || !client.CanSwipeFrom(e.Source as Visual))
            return;

        _swipeClient = client;
        var point = e.GetPosition(this);
        _swipe.Begin(point.X, point.Y);
        _samples.Clear();
        AddSample(point.X);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_swipe is null || _swipeClient is null)
            return;

        var point = e.GetPosition(this);
        AddSample(point.X);
        var wasDragging = _swipe.IsDragging;
        if (!_swipe.Move(point.X, point.Y, _swipeClient.AllowedSwipeSign))
            return;

        if (!wasDragging)
        {
            e.Pointer.Capture(this);
            _swipeClient.OnSwipeStarted();
        }

        _swipeClient.OnSwipeMoved(_swipe.Offset);
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // A finger that stopped before letting go sends no more moves: without this its old speed would still count.
        if (_swipe is { IsDragging: true })
            AddSample(e.GetPosition(this).X);
        FinishSwipe(cancelled: false, e.Pointer);
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Losing the capture to anything but this view while dragging is a cancel; releasing it ourselves is not.
        if (_swipe is { IsDragging: true } && !ReferenceEquals(e.Pointer.Captured, this))
            FinishSwipe(cancelled: true, e.Pointer);
    }

    private void FinishSwipe(bool cancelled, IPointer pointer)
    {
        if (_swipeClient is { } client && _swipe is { IsDragging: true })
        {
            var offset = _swipe.Offset;
            var velocity = CurrentVelocity();
            EndSwipeTracking();
            if (ReferenceEquals(pointer.Captured, this))
                pointer.Capture(null);
            client.OnSwipeEnded(offset, velocity, cancelled);
            return;
        }

        EndSwipeTracking();
    }

    private void AddSample(double x)
    {
        var now = Environment.TickCount64;
        _samples.Enqueue((now, x));
        while (_samples.Count > 1 && now - _samples.Peek().Tick > 100)
            _samples.Dequeue();
    }

    private double CurrentVelocity()
    {
        if (_samples.Count < 2)
            return 0;

        var first = _samples.Peek();
        var last = _samples.Last();
        var seconds = (last.Tick - first.Tick) / 1000.0;
        return seconds <= 0 ? 0 : (last.X - first.X) / seconds;
    }

    private void EndSwipeTracking()
    {
        _swipe?.Reset();
        _swipeClient = null;
        _samples.Clear();
    }
}
