namespace Gheychi.Core.Notifications;

/// <summary>Written from the UI thread, read from the SMS receiver's background thread.</summary>
public sealed class ActiveChatState : IActiveChatState
{
    private long _openThreadId;
    private long _windowThreadId;
    private int _appVisible;

    public bool IsAppVisible => Volatile.Read(ref _appVisible) == 1;

    public bool IsThreadOnScreen(long threadId) =>
        IsThreadInWindow(threadId)
        || (threadId > 0
            && IsAppVisible
            && Interlocked.Read(ref _openThreadId) == threadId);

    /// <summary>True while this conversation is shown in the small chat window, whatever the app itself has open.</summary>
    public bool IsThreadInWindow(long threadId) =>
        threadId > 0 && Interlocked.Read(ref _windowThreadId) == threadId;

    public void SetOpenThread(long threadId) => Interlocked.Exchange(ref _openThreadId, threadId);

    public void ClearOpenThread() => Interlocked.Exchange(ref _openThreadId, 0);

    public void SetWindowThread(long threadId) => Interlocked.Exchange(ref _windowThreadId, threadId);

    public void SetAppVisible(bool visible) => Volatile.Write(ref _appVisible, visible ? 1 : 0);
}
