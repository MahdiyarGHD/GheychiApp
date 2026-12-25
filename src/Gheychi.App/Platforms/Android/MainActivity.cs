using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Android.Speech;
using Android.Views;
using AndroidX.Core.View;
using Avalonia.Android;
using Gheychi.App.Gestures;
using Gheychi.App.Platforms.Android.Notifications;

namespace Gheychi.App;

[Activity(
    // A fixed name, because the launcher aliases in AndroidManifest.xml point at it. The launcher entry itself is the
    // alias, so MainLauncher is off: otherwise both icons would show.
    Name = "com.evergreen.gheychiapp.MainActivity",
    Exported = true,
    Label = "@string/app_name",
    Theme = "@style/Gheychi.Splash",
    // One instance for the whole app: another app's intent (a contact's message button, the share sheet) used to start
    // a second one in its own task, and both then answered the request through the same static events.
    LaunchMode = LaunchMode.SingleTask,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.LayoutDirection)]
[IntentFilter(
    [Intent.ActionSendto, Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["sms", "smsto", "mms", "mmsto"])]
// The share sheet: a text sent to a conversation.
[IntentFilter(
    [Intent.ActionSend],
    Categories = [Intent.CategoryDefault],
    DataMimeType = "text/plain")]
// Photos, one or several, with or without a text.
[IntentFilter(
    [Intent.ActionSend, Intent.ActionSendMultiple],
    Categories = [Intent.CategoryDefault],
    DataMimeType = "image/*")]
public class MainActivity : AvaloniaMainActivity
{
    public const int VoiceSearchRequestCode = 7301;
    public const int DefaultSmsRequestCode = 7302;
    public const int WallpaperPickRequestCode = 7303;
    public const int BackupFileRequestCode = 7304;

    /// <summary>Raised whenever the app comes back to the front, e.g. from a system prompt such as the default-SMS-app dialog.</summary>
    public static event Action? Resumed;

    /// <summary>Raised with the recognised text, or null when the user cancelled / nothing was heard.</summary>
    public static event Action<string?>? VoiceSearchCompleted;

    /// <summary>The photo picker closed: the picked image, or null.</summary>
    public static event Action<global::Android.Net.Uri?>? WallpaperPicked;

    /// <summary>The file picker for a backup closed: the chosen file, or null.</summary>
    public static event Action<global::Android.Net.Uri?>? BackupFilePicked;

    // Once per process: the launch window let the first frame through, or stopped waiting for it. Work that is not on the
    // first frame (the other tabs, the badges, the provider refresh) waits for this, not for a delay that could end
    // in the middle of a slow launch's first render.
    private static readonly TaskCompletionSource FirstFrameShown = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static Task FirstFrame => FirstFrameShown.Task;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Services.StartupTiming.Mark("activity.oncreate");
        // Nothing waits forever on a first frame that never comes (no window, or the app left during the launch).
        _ = Task.Delay(FirstFrameWait * 2).ContinueWith(_ => FirstFrameShown.TrySetResult(), TaskScheduler.Default);
        // The first view is built during base.OnCreate, and has to know a notified chat is coming.
        ChatLaunchRequests.FromIntent(Intent);
        SpamTabRequests.FromIntent(Intent);
#if SELF_UPDATE
        AboutScreenRequests.FromIntent(Intent);
#endif
        // Ended by Android behind a picker, the app gets its old intent back, without the mark that it was answered.
        if (savedInstanceState is null)
            ExternalSendRequests.FromIntent(Intent);

        Platform.CurrentActivity = this;
        base.OnCreate(savedInstanceState);
        // After MainView's constructor Avalonia still builds its view, attaches the tree and styles it, all in here.
        Services.StartupTiming.Mark("activity.created");
        Services.StartupTiming.MarkGc("activity.created");
        ApplySystemBarIcons();
        HoldFirstDrawUntilRendered();
        _ = FirstFrame.ContinueWith(_ => Platforms.Android.Mms.MmsFileActions.DeleteOldCopies(), TaskScheduler.Default);
        _ = FirstFrame.ContinueWith(_ => Platforms.Android.Mms.MmsOutbox.CleanUpAsync(), TaskScheduler.Default);
    }

    // The longest the launch window waits for the first frame: a slow start shows the splash longer, never a stuck one.
    private static readonly TimeSpan FirstFrameWait = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Avalonia draws into a SurfaceView, a hole through the window that is black until its first frame arrives.
    /// Android takes the splash away as soon as the window itself has drawn, which came before that frame: a black
    /// flash between the splash and the app. The window's first draw now waits until Avalonia has rendered.
    /// </summary>
    private void HoldFirstDrawUntilRendered()
    {
        if (Window?.DecorView is not { } decor)
        {
            FirstFrameShown.TrySetResult();
            return;
        }

        var rendered = false;
        var deadline = SystemClock.UptimeMillis() + (long)FirstFrameWait.TotalMilliseconds;
        decor.ViewTreeObserver?.AddOnPreDrawListener(new FirstDrawGate(decor, () => rendered || SystemClock.UptimeMillis() > deadline));
        _ = WaitForFirstFrameAsync(decor, deadline).ContinueWith(_ =>
        {
            rendered = true;
            Services.StartupTiming.Mark("gate.open");
            Services.StartupTiming.MarkGc("gate.open");
            Services.StartupTiming.Finish();
            FirstFrameShown.TrySetResult();
        }, TaskScheduler.Default);
    }

    private static async Task WaitForFirstFrameAsync(View root, long deadline)
    {
        // The surface is created on the window's first layout, before its first draw.
        SurfaceView? surface = null;
        while ((surface ??= FindSurfaceView(root))?.Holder?.Surface?.IsValid != true)
        {
            if (SystemClock.UptimeMillis() > deadline)
                return;
            await Task.Delay(16);
        }

        Services.StartupTiming.Mark("surface.valid");
        if (Ui.MainView.Current is not { } view
            || Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(view)?.Compositor is not { } compositor)
            return;

        // The first frame shown is the inbox as it was left, not an empty list that fills a moment later.
        var left = deadline - SystemClock.UptimeMillis();
        if (left > 0)
            await Task.WhenAny(view.InboxPainted, Task.Delay(TimeSpan.FromMilliseconds(left)));
        Services.StartupTiming.Mark("inbox.wait.done");

        // A frame rendered before the surface existed went nowhere; the second batch from now is drawn on the surface.
        // It is asked for once the first has reached the render thread, not after that frame and a trip back through
        // the UI queue (which the held draw serves once per vsync): batches are applied at the start of a render tick,
        // so the second still lands in a later tick than the first.
        await compositor.RequestCompositionBatchCommitAsync().Processed;
        Services.StartupTiming.Mark("frame1.processed");
        // Nothing after this needs the UI thread.
        await compositor.RequestCompositionBatchCommitAsync().Rendered.ConfigureAwait(false);
        Services.StartupTiming.Mark("frame2.rendered");
    }

    private static SurfaceView? FindSurfaceView(View view)
    {
        if (view is SurfaceView surface)
            return surface;

        if (view is ViewGroup group)
        {
            for (var i = 0; i < group.ChildCount; i++)
            {
                if (group.GetChildAt(i) is { } child && FindSurfaceView(child) is { } found)
                    return found;
            }
        }

        return null;
    }

    private sealed class FirstDrawGate(View root, Func<bool> canDraw) : Java.Lang.Object, ViewTreeObserver.IOnPreDrawListener
    {
        public bool OnPreDraw()
        {
            if (!canDraw())
                return false;

            if (root.ViewTreeObserver is { IsAlive: true } observer)
                observer.RemoveOnPreDrawListener(this);
            return true;
        }
    }

    /// <summary>
    /// Replaces the splash behind the app with the app's own background. The window shows through wherever the app has
    /// not drawn yet: the keyboard's place while it slides up was the splash's colour, a white flash.
    /// </summary>
    public static void UseAppBackground() =>
        Platform.CurrentActivity?.Window?.SetBackgroundDrawable(
            new Android.Graphics.Drawables.ColorDrawable(global::Android.Graphics.Color.ParseColor(ThemeState.IsDark ? "#121212" : "#F1F3F4")));

    /// <summary>For a screen that is black in either theme; false gives the bars back to the page.</summary>
    public static void UseBlackBars(bool black)
    {
        Ui.MainView.ColorSystemBars(black);
        (Platform.CurrentActivity as MainActivity)?.ApplySystemBarIcons(black);
    }

    // The bars are drawn over the app's own background, so their icons follow the theme in use.
    private void ApplySystemBarIcons(bool onBlack = false)
    {
        if (Window is not { DecorView: { } decor } window)
            return;

        var controller = WindowCompat.GetInsetsController(window, decor);
        controller.AppearanceLightStatusBars = !ThemeState.IsDark && !onBlack;
        controller.AppearanceLightNavigationBars = !ThemeState.IsDark && !onBlack;
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        ChatLaunchRequests.FromIntent(intent);
        SpamTabRequests.FromIntent(intent);
#if SELF_UPDATE
        AboutScreenRequests.FromIntent(intent);
#endif
        ExternalSendRequests.FromIntent(intent);
    }

    protected override void OnResume()
    {
        Services.StartupTiming.Mark("activity.resume");
        base.OnResume();
        Platform.CurrentActivity = this;
        ChatPresence.AppVisibilityChanged(true);
        ViewModels.ChatViewModel.MarkActiveThreadSeen();
        ChatLaunchRequests.RaiseIfPending();
        SpamTabRequests.RaiseIfPending();
        ExternalSendRequests.RaiseIfPending();
        Resumed?.Invoke();
        Services.StartupTiming.Mark("activity.resumed");
    }

    protected override void OnPause()
    {
        ViewModels.ChatViewModel.FlushActiveDraft();
        ChatPresence.AppVisibilityChanged(false);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        if (ReferenceEquals(Platform.CurrentActivity, this))
            Platform.CurrentActivity = null;
        base.OnDestroy();
    }

    public override bool DispatchTouchEvent(MotionEvent? ev)
    {
        UserActivity.Touched();
        return base.DispatchTouchEvent(ev);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        Permissions.OnRequestPermissionsResult(requestCode);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);

        if (Platforms.Android.Mms.AttachmentPicker.OnResult(requestCode, resultCode, data))
            return;

        if (requestCode == WallpaperPickRequestCode)
        {
            WallpaperPicked?.Invoke(resultCode == Result.Ok ? data?.Data : null);
            return;
        }

        if (requestCode == BackupFileRequestCode)
        {
            BackupFilePicked?.Invoke(resultCode == Result.Ok ? data?.Data : null);
            return;
        }

        if (requestCode != VoiceSearchRequestCode)
            return;

        string? text = null;
        if (resultCode == Result.Ok)
            text = data?.GetStringArrayListExtra(RecognizerIntent.ExtraResults)?.FirstOrDefault();

        VoiceSearchCompleted?.Invoke(text);
    }
}
