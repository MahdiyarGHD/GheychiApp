using Android.App;
using Android.Content;
using Android.Widget;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.Core.Models;
using Gheychi.Core.Services;
using AndroidXRemoteInput = AndroidX.Core.App.RemoteInput;

namespace Gheychi.App.Platforms.Android.Receivers;

/// <summary>The "Mark as read" and inline "Reply" buttons of a message notification.</summary>
[BroadcastReceiver(
    Name = "com.evergreen.gheychiapp.NotificationActionReceiver",
    Exported = false)]
public sealed class NotificationActionReceiver : BroadcastReceiver
{
    public const string ActionMarkRead = "com.evergreen.gheychiapp.NOTIFICATION_MARK_READ";
    public const string ActionReply = "com.evergreen.gheychiapp.NOTIFICATION_REPLY";
    public const string ActionCopyCode = "com.evergreen.gheychiapp.NOTIFICATION_COPY_CODE";

    /// <summary>How long a reply waits for the radio before the notification is dismissed anyway; the send itself carries on.</summary>
    private static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(4);

    /// <summary>Raised on the main thread after a notification action changed stored messages.</summary>
    public static event Action<long>? ThreadsChanged;

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
            return;

        var threadId = intent.GetLongExtra(NotificationIds.ExtraThreadId, 0);
        if (threadId <= 0)
            return;

        var action = intent.Action;
        var address = intent.GetStringExtra(NotificationIds.ExtraAddress) ?? string.Empty;
        var subId = intent.GetIntExtra(NotificationIds.ExtraSubId, -1);
        var mayBeGroup = intent.GetBooleanExtra(NotificationIds.ExtraMayBeGroup, false);
        var replyText = action == ActionReply ? ReadReplyText(intent) : null;
        var code = action == ActionCopyCode ? intent.GetStringExtra(NotificationIds.ExtraCode) : null;

        var pending = GoAsync();
        Task.Run(async () =>
        {
            try
            {
                if (action == ActionMarkRead)
                    MarkRead(context, threadId);
                else if (action == ActionReply)
                    await ReplyAsync(context, threadId, address, subId, replyText, mayBeGroup);
                else if (action == ActionCopyCode)
                    CopyCode(context, threadId, code);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Notification action failed: {ex}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }

    // The code is on the clipboard, and with it taken the message is read: its notification goes.
    private static void CopyCode(Context context, long threadId, string? code)
    {
        if (string.IsNullOrEmpty(code))
            return;

        OtpClipboard.CopyWithFeedback(context, code);
        MarkRead(context, threadId);
    }

    private static string? ReadReplyText(Intent intent)
    {
        var text = AndroidXRemoteInput.GetResultsFromIntent(intent)?.GetCharSequence(MessageNotifier.ReplyKey)?.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static void MarkRead(Context context, long threadId)
    {
        AndroidSmsService.MarkThreadRead(context, threadId);
        MainThread.BeginInvokeOnMainThread(() => RaiseThreadsChanged(threadId));
    }

    private static async Task ReplyAsync(Context context, long threadId, string address, int subId, string? text, bool mayBeGroup)
    {
        // A notification from before an update of the app has one member's number.
        var group = AndroidSmsService.ReadGroup(context, threadId, out var isRead);
        // Neither then nor now is it known who is in it: an SMS to the sender alone would pass for an answer to everyone.
        var isUnknown = mayBeGroup && !isRead;
        address = group ?? address;
        if (text is null || (group is null && !ThreadProfileActions.CanReply(address)))
        {
            MessageNotifier.Refresh(context, threadId, address, subId);
            return;
        }

        var sms = IPlatformApplication.Current?.Services.GetService<ISmsService>();
        var result = SmsSendResult.Failed;
        var notice = LocalizationManager.Instance["Notification_ReplyFailed"];
        if (isUnknown || !ThreadProfileActions.CanReply(address))
        {
            // Stays failed.
        }
        else if (GroupConversation.IsGroup(address))
        {
            var outcome = await MmsOutbox.SendAsync(context, GroupConversation.People(address), text, null, subId, threadId);
            if (outcome.IsAccepted)
            {
                await Task.WhenAny(outcome.HandedOver, Task.Delay(ReplyWait));
                result = SmsSendResult.Pending;
            }

            notice = outcome.Notice ?? notice;
        }
        else if (sms is not null)
        {
            // SendSmsAsync stores the row and hands it to the radio first; waiting longer only learns the outcome.
            var send = sms.SendSmsAsync(address, text, subId);
            var finished = await Task.WhenAny(send, Task.Delay(ReplyWait));
            result = finished == send ? send.Result : SmsSendResult.Pending;
        }

        if (result == SmsSendResult.Failed)
        {
            // Left unread and shown again, so the notification does not stay stuck on its progress spinner.
            MessageNotifier.Refresh(context, threadId, address, subId);
            MainThread.BeginInvokeOnMainThread(() =>
                Toast.MakeText(context, notice, ToastLength.Long)?.Show());
        }
        else
        {
            AndroidSmsService.MarkThreadRead(context, threadId);
        }

        MainThread.BeginInvokeOnMainThread(() => RaiseThreadsChanged(threadId));
    }

    internal static void RaiseThreadsChanged(long threadId)
    {
        try
        {
            ThreadsChanged?.Invoke(threadId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ThreadsChanged handler failed: {ex}");
        }
    }
}
