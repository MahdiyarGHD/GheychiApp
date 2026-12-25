using Android.App;
using Android.Graphics.Drawables;
using Android.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Platforms.Android.Receivers;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.ViewModels;

namespace Gheychi.App.Controls;

/// <summary>
/// The small chat window: the newest messages of one conversation and a reply box. It runs on the chat's own model, so
/// drafts, the send delay and the SIM are the same as in the app. Everything else is one tap away, in the full chat.
/// shortcut: only the newest page is shown, load older pages when reading back here is asked for.
/// </summary>
public partial class ChatWindowView : UserControl
{
    private const double PopupHeight = 460;
    private const double PopupGap = 12;

    private ChatViewModel? _vm;
    private TopLevel? _topLevel;
    private GlobalLayoutListener? _layoutListener;
    private bool _loaded;
    private bool _isBubble;

    public ChatWindowView()
    {
        InitializeComponent();
        FontFamily = AppFonts.Regular;
        FlowDirection = CultureService.GetFlowDirection();
        TopLevel.SetAutoSafeAreaPadding(this, false);
        SimDigit.RenderTransform = new TranslateTransform(0, AppFonts.BadgeDigitOffsetY + 1.4);
        TextInputOptions.SetMultiline(MessageEntry, true);
        TextInputOptions.SetReturnKeyType(MessageEntry, TextInputReturnKeyType.Return);
        MessagesList.AddHandler(TappedEvent, OnMessageTapped);

        // As in ChatView: a release on a button would take the focus from the box, and the keyboard would close.
        Composer.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.Source is Visual source && !source.GetSelfAndVisualAncestors().Contains(MessageEntry))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>The window's own activity: the app's may be behind it, or not exist.</summary>
    public Activity? Host { get; init; }

    /// <summary>Android draws a bubble's frame and closes it; the popup has a card and a close button of its own.</summary>
    public bool IsBubble
    {
        get => _isBubble;
        init
        {
            _isBubble = value;
            if (!value)
                return;

            CloseButton.IsVisible = false;
            Card.CornerRadius = default;
            Card.MaxWidth = double.PositiveInfinity;
            Card.VerticalAlignment = VerticalAlignment.Stretch;
        }
    }

    public event Action? CloseRequested;

    public event Action? FullChatRequested;

    // ---- Conversation -------------------------------------------------------------------------

    public async void Open(ChatLaunchRequest request)
    {
        Close();
        var thread = ThreadItem.ForConversation(request.ThreadId, request.SubId, request.Name, request.Address);
        var vm = new ChatViewModel { Thread = thread, RowDispatcher = ChangeRow };
        _vm = vm;
        _loaded = false;
        DataContext = vm;
        vm.MessagesAppended += OnMessagesAppended;
        vm.Pending.Attach();
        vm.StartLiveUpdates(inWindow: true);

        try
        {
            var data = await Task.Run(() => vm.FetchMessagesAsync(
                thread, unreadHint: ConversationReader.CountUnread(Platform.AppContext, thread.ThreadId)));
            if (!ReferenceEquals(vm, _vm))
                return;

            vm.ApplyMessages(data, data.RawCount);
            _loaded = true;
            MessagesList.ScrollToEnd();
            MarkSeen();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Opening the small chat window failed: {ex}");
        }
    }

    /// <summary>Marks the conversation read, once its messages are both loaded and on screen.</summary>
    public void MarkSeen()
    {
        if (_loaded && _vm is { } vm && ChatPresence.IsThreadInWindow(vm.Thread.ThreadId))
            vm.MarkThreadSeen();
    }

    public void FlushDraft() => _vm?.FlushDraft();

    public void Close()
    {
        if (_vm is not { } vm)
            return;

        _vm = null;
        vm.MessagesAppended -= OnMessagesAppended;
        vm.Pending.Detach();
        vm.StopLiveUpdates();
        // The inbox, and the chat if the app has it open, take over what was read and sent here.
        ChatViewModel.InvalidateThread(vm.Thread.ThreadId);
        NotificationActionReceiver.RaiseThreadsChanged(vm.Thread.ThreadId);
    }

    private void OnMessagesAppended() => MessagesList.ScrollToEnd();

    private void ChangeRow(Action change)
    {
        var atEnd = MessagesList.IsAtBottom;
        change();
        if (atEnd)
            MessagesList.ScrollToEnd();
    }

    private async void OnMessageTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is not { } vm || ChatView.MessageOf(e.Source) is not { } message)
            return;

        // A link is opened from the full chat, where its menu shows the real address first.
        if (e.Source is TextBlock block && message.HasLink && RichText.LinkAt(block, e.GetPosition(block), message) is not null)
        {
            FullChatRequested?.Invoke();
            return;
        }

        var part = (e.Source as Visual)?.GetSelfAndVisualAncestors()
            .TakeWhile(v => !ReferenceEquals(v, MessagesList))
            .OfType<Control>()
            .Select(c => c.Tag as string)
            .FirstOrDefault(tag => tag is not null);

        // The photo, the file or the contact is opened from the full chat too.
        if (part?.StartsWith(ChatView.MmsPart, StringComparison.Ordinal) == true || (part == "bubble" && message.OnlyLine is not null))
        {
            FullChatRequested?.Invoke();
        }
        else if (part == "copycode" && message is { CopyableCode: { } code, CodeCopied: false } && OtpClipboard.Copy(Platform.AppContext, code))
        {
            message.CodeCopied = true;
            await Task.Delay(ChatView.CodeCopiedShown);
            message.CodeCopied = false;
        }
        else if (part == "failed" && (!message.IsUnconfirmed || await ConfirmAsync("Chat_ResendTitle", "Chat_ResendUnconfirmedMessage", "Chat_ResendButton")))
        {
            vm.Retry(message);
        }
    }

    // ---- Sending ------------------------------------------------------------------------------

    private async void OnSendTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is not { } vm || string.IsNullOrWhiteSpace(vm.Draft))
            return;

        // The draft has attachments or a time, which are not shown here: only the text would go, and at once.
        if (vm.Attachments.IsBusy || vm.Attachments.HasItems || vm.Attachments.SendAtMillis is not null)
        {
            FullChatRequested?.Invoke();
            return;
        }

        if (vm.IsUnsettled(vm.Draft)
            && (!await ConfirmAsync("Chat_StillSendingTitle", "Chat_StillSendingMessage", "Chat_SendAnyway") || !ReferenceEquals(vm, _vm)))
            return;

        // Text alone, to a group.
        if (vm.HasMoreThanText)
            await vm.SendAttachedAsync();
        else
            vm.Send();
        MessagesList.ScrollToEnd();
    }

    private void OnSimTapped(object? sender, TappedEventArgs e) => _vm?.ToggleSim();

    private void OnUndoTapped(object? sender, TappedEventArgs e) => _vm?.UndoHeld();

    // The app's own dialogs are drawn inside the app's window, which is not this one.
    private Task<bool> ConfirmAsync(string title, string message, string accept)
    {
        var answer = new TaskCompletionSource<bool>();
        if (Host is null)
            return Task.FromResult(false);

        var loc = LocalizationManager.Instance;
        using var builder = new AndroidX.AppCompat.App.AlertDialog.Builder(Host);
        builder.SetTitle(loc[title]);
        builder.SetMessage(loc[message]);
        builder.SetPositiveButton(loc[accept], (_, _) => answer.TrySetResult(true));
        builder.SetNegativeButton(loc["Chat_Cancel"], (_, _) => answer.TrySetResult(false));
        var dialog = builder.Create();
        dialog.DismissEvent += (_, _) => answer.TrySetResult(false);
        dialog.Show();
        return answer.Task;
    }

    // ---- Window -------------------------------------------------------------------------------

    private void OnOutsideTapped(object? sender, TappedEventArgs e)
    {
        if (!IsBubble)
            CloseRequested?.Invoke();
    }

    private void OnCardTapped(object? sender, TappedEventArgs e) => e.Handled = true;

    private void OnCloseTapped(object? sender, TappedEventArgs e) => CloseRequested?.Invoke();

    private void OnFullChatTapped(object? sender, TappedEventArgs e) => FullChatRequested?.Invoke();

    // Avalonia makes every window it opens opaque and white, whatever the activity's theme says.
    private void MakeSeeThrough(TopLevel root)
    {
        root.Background = Brushes.Transparent;
        root.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            return;

        // Below Android 11 Avalonia turns the hint down and keeps its two white layers.
        Host?.Window?.SetBackgroundDrawable(new ColorDrawable(global::Android.Graphics.Color.Transparent));
        if (root.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_TransparencyFallback") is { } fallback)
            fallback.Background = null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is null)
            return;

        if (!IsBubble)
            MakeSeeThrough(_topLevel);

        _topLevel.ScalingChanged += OnWindowChanged;
        _topLevel.SizeChanged += OnWindowSizeChanged;
        if (_topLevel.InsetsManager is { } insets)
        {
            // As in MainView: from Android 11 the keyboard's room is made here, below it Android resizes the window.
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
                insets.DisplayEdgeToEdgePreference = true;
            insets.SafeAreaChanged += OnWindowChanged;
        }
        if (_topLevel.InputPane is { } pane)
            pane.StateChanged += OnWindowChanged;
        if (Host?.Window?.DecorView.ViewTreeObserver is { IsAlive: true } observer)
        {
            _layoutListener = new GlobalLayoutListener(() => Dispatcher.UIThread.Post(ApplyInsets));
            observer.AddOnGlobalLayoutListener(_layoutListener);
        }

        ApplyInsets();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_topLevel is null)
            return;

        _topLevel.ScalingChanged -= OnWindowChanged;
        _topLevel.SizeChanged -= OnWindowSizeChanged;
        if (_topLevel.InsetsManager is { } insets)
            insets.SafeAreaChanged -= OnWindowChanged;
        if (_topLevel.InputPane is { } pane)
            pane.StateChanged -= OnWindowChanged;
        if (_layoutListener is not null && Host?.Window?.DecorView.ViewTreeObserver is { IsAlive: true } observer)
            observer.RemoveOnGlobalLayoutListener(_layoutListener);
        _layoutListener = null;
        _topLevel = null;
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => ApplyInsets();

    // The keyboard is still sliding when its first report comes, so the room is measured once more after it settled.
    private void OnWindowChanged(object? sender, EventArgs e)
    {
        ApplyInsets();
        DispatcherTimer.RunOnce(ApplyInsets, TimeSpan.FromMilliseconds(140));
    }

    private void ApplyInsets()
    {
        if (_topLevel is not { Bounds.Height: > 0 } window)
            return;

        var safe = window.InsetsManager?.SafeAreaPadding ?? default;
        var bottom = Math.Max(safe.Bottom, KeyboardHeight(window));
        var room = new Thickness(safe.Left, safe.Top, safe.Right, bottom);
        if (!IsBubble)
            room += new Thickness(PopupGap);

        var atEnd = MessagesList.IsAtBottom;
        // A bubble's card is the whole window: the bars and the keyboard are kept clear inside it.
        if (IsBubble)
            Card.Padding = room;
        else
        {
            Card.Margin = room;
            Card.Height = Math.Clamp(window.Bounds.Height - room.Top - room.Bottom, 0, PopupHeight);
        }

        if (atEnd && _loaded)
            Dispatcher.UIThread.Post(MessagesList.ScrollToEnd, DispatcherPriority.Background);
    }

    private double KeyboardHeight(TopLevel window)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30) || Host?.Window?.DecorView.RootWindowInsets is not { } insets
            || !insets.IsVisible(WindowInsets.Type.Ime()))
            return 0;

        return insets.GetInsets(WindowInsets.Type.Ime()).Bottom / Math.Max(1, window.RenderScaling);
    }

    private sealed class GlobalLayoutListener(Action onLayout) : Java.Lang.Object, ViewTreeObserver.IOnGlobalLayoutListener
    {
        public void OnGlobalLayout() => onLayout();
    }
}
