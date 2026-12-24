using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using Gheychi.App.Controls;
using Gheychi.App.Platforms.Android.Notifications;

namespace Gheychi.App;

/// <summary>
/// One conversation in a small window over the app in use, opened by a tapped notification. It has a task of its own,
/// so closing it goes back to that app and not to Gheychi. The full app is only started when asked for.
/// </summary>
[Activity(
    Exported = false,
    Theme = "@style/Gheychi.ChatPopup",
    LaunchMode = LaunchMode.SingleInstance,
    TaskAffinity = "",
    ExcludeFromRecents = true,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = HandledChanges)]
public class ChatWindowActivity : AvaloniaActivity
{
    protected const ConfigChanges HandledChanges =
        ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.LayoutDirection;

    private ChatWindowView? _view;
    private ChatLaunchRequest? _request;

    protected virtual bool IsBubble => false;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _request = ChatLaunchRequests.Read(Intent);
        if (_request is null)
        {
            FinishAndRemoveTask();
            return;
        }

        _view = new ChatWindowView { Host = this, IsBubble = IsBubble };
        _view.CloseRequested += FinishAndRemoveTask;
        _view.FullChatRequested += OpenFullChat;
        Content = _view;
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (ChatLaunchRequests.Read(intent) is not { } request)
            return;

        // The activity is started again after this, or was never stopped; both read the request.
        Intent = intent;
        _view?.FlushDraft();
        _request = request;
        _view?.Open(request);
    }

    // Read again on every return: what was sent, delivered or received meanwhile is then right without following it.
    protected override void OnStart()
    {
        base.OnStart();
        if (_request is not null)
            _view?.Open(_request);
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (_request is null)
            return;

        ChatPresence.WindowShown(_request.ThreadId, IsBubble);
        _view?.MarkSeen();
    }

    protected override void OnPause()
    {
        ChatPresence.WindowHidden();
        // Before the app behind this window resumes, which reads the draft again.
        _view?.FlushDraft();
        base.OnPause();
    }

    protected override void OnStop()
    {
        _view?.Close();
        base.OnStop();
    }

    private void OpenFullChat()
    {
        if (_request is null)
            return;

        _view?.FlushDraft();
        StartActivity(MessageNotifier.ChatIntent(this, typeof(MainActivity), _request.ThreadId, _request.Address, _request.Name, _request.SubId));
        if (!IsBubble)
            FinishAndRemoveTask();
    }
}

/// <summary>The same window inside an Android conversation bubble.</summary>
[Activity(
    Exported = false,
    Theme = "@style/Gheychi.ChatBubble",
    ResizeableActivity = true,
    AllowEmbedded = true,
    DocumentLaunchMode = DocumentLaunchMode.Always,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = HandledChanges)]
public sealed class ChatBubbleActivity : ChatWindowActivity
{
    protected override bool IsBubble => true;
}
