using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Receivers;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.Core.Mms;
using Gheychi.Core.Notifications;
using Gheychi.Core.Services;
using AndroidXPerson = AndroidX.Core.App.Person;
using AndroidXRemoteInput = AndroidX.Core.App.RemoteInput;
using Gheychi.App.Theming;

namespace Gheychi.App.Platforms.Android.Notifications;

/// <summary>
/// One notification per conversation, rebuilt from the provider's unread messages so it is right even
/// when the process was killed since the last message. The conversations are grouped under a summary.
/// </summary>
internal static class MessageNotifier
{
    public const string ReplyKey = "reply_text";

    private const int MinConversationsForSummary = 2;

    internal static readonly int AccentColor = global::Android.Graphics.Color.ParseColor(ThemeState.Accent.Hex(AccentRole.Solid, false)).ToArgb();
    private static int _smallIcon;

    /// <summary>A new message arrived: alert, unless <paramref name="silent"/>.</summary>
    public static void Show(Context context, IncomingMessage message, bool silent) =>
        Post(context, message.ThreadId, message.Address, message.SubId,
            new UnreadMessage(message.Body, message.TimestampMillis, message.Address, message.IsMms), silent, onlyAlertOnce: false);

    /// <summary>Re-posts the conversation without alerting, e.g. to end an inline reply's progress spinner.</summary>
    public static void Refresh(Context context, long threadId, string address, int subId) =>
        Post(context, threadId, address, subId, incoming: null, silent: false, onlyAlertOnce: true);

    /// <summary>Dismisses the conversation's notification. Talks to the notification service: call it off the UI thread.</summary>
    public static void Cancel(Context context, long threadId) => CancelMany(context, [threadId]);

    /// <summary>Dismisses several conversations' notifications with one look at what is showing.</summary>
    public static void CancelMany(Context context, IEnumerable<long> threadIds)
    {
        try
        {
            var active = ActiveConversationIds(context);
            var manager = NotificationManagerCompat.From(context);
            var cancelled = false;
            foreach (var threadId in threadIds)
            {
                if (ChatPresence.IsThreadInBubble(threadId) && ChatBubbles.HideNotification(context, threadId))
                    continue;

                var id = NotificationIds.ForThread(threadId);
                if (!active.Remove(id))
                    continue;

                manager.Cancel(id);
                cancelled = true;
            }

            // Android removes a group's children along with its summary, so the summary may only go once none are left:
            // a group of one is shown as that notification alone.
            if (cancelled && active.Count == 0)
                manager.Cancel(NotificationIds.SummaryId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Cancel notification failed: {ex}");
        }
    }

    public static bool IsShown(Context context, long threadId) => ActiveConversationIds(context).Contains(NotificationIds.ForThread(threadId));

    private static HashSet<int> ActiveConversationIds(Context context)
    {
        var ids = new HashSet<int>();
        if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            return ids;

        foreach (var active in manager.GetActiveNotifications() ?? [])
        {
            if (active.Id != NotificationIds.SummaryId && active.Notification?.Group == NotificationIds.GroupKey)
                ids.Add(active.Id);
        }

        return ids;
    }

    private static void Post(
        Context context, long threadId, string address, int subId, UnreadMessage? incoming, bool silent, bool onlyAlertOnce)
    {
        var manager = NotificationManagerCompat.From(context);
        if (!manager.AreNotificationsEnabled())
            return;

        // The caller knows the sender of one message; the notification, and the answer to it, are the conversation's.
        var group = AndroidSmsService.ReadGroup(context, threadId, out var isRead);
        address = group ?? address;
        var unread = ConversationReader.ReadUnread(context, threadId);
        if (unread.Count == 0 && incoming is { } fallback)
            unread.Add(fallback);

        // An SMS is always from the one person of its conversation; who else an MMS went to, nobody could say.
        var mayBeGroup = group is null && !isRead && (incoming?.IsMms == true || unread.Any(m => m.IsMms));
        // The chat it opens then has a member it cannot write to, and takes no message for the sender alone.
        var openAddress = mayBeGroup ? GroupConversation.AddressOf([address, MmsConversation.UnknownSender]) : address;

        var id = NotificationIds.ForThread(threadId);
        if (unread.Count == 0)
        {
            Cancel(context, threadId);
            return;
        }

        NotificationChannels.Ensure(context);

        var name = NameOf(context, address);
        // Drawn by the system in the phone's direction; the plain name still goes into the open intent below.
        var shownName = LtrNumbers.Wrap(name);
        var last = unread[^1];

        var builder = new NotificationCompat.Builder(context, NotificationChannels.ChannelFor(context, address));
        builder.SetSmallIcon(SmallIcon(context));
        builder.SetColor(AccentColor);
        builder.SetContentTitle(shownName);
        builder.SetContentText(last.Body);
        builder.SetStyle(BuildStyle(context, shownName, address, unread));
        builder.SetCategory(NotificationCompat.CategoryMessage);
        builder.SetPriority(NotificationCompat.PriorityHigh);
        builder.SetDefaults(NotificationCompat.DefaultAll);
        builder.SetWhen(last.TimestampMillis);
        builder.SetShowWhen(true);
        builder.SetAutoCancel(true);
        builder.SetGroup(NotificationIds.GroupKey);
        builder.SetOnlyAlertOnce(onlyAlertOnce);
        builder.SetSilent(silent);
        builder.SetContentIntent(Gheychi.App.Services.AppPreferences.OpenInSmallWindow
            ? ActivityIntent(context, ChatIntent(context, typeof(ChatWindowActivity), threadId, openAddress, name, subId), threadId, PendingIntentFlags.Immutable)
            : OpenIntent(context, threadId, openAddress, name, subId));
        var bubble = Gheychi.App.Services.AppPreferences.ChatBubbles && ThreadProfileActions.CanReply(openAddress);
        ChatBubbles.Attach(context, builder, threadId, openAddress, name, shownName, subId, bubble);
        // A code that is still fresh is one tap from the clipboard, before the other actions.
        var code = FreshCode(last);
        if (code is { } freshCode)
            builder.AddAction(BuildCopyCodeAction(context, threadId, address, subId, freshCode));
        if (ThreadProfileActions.CanReply(address))
            builder.AddAction(BuildReplyAction(context, threadId, address, subId, mayBeGroup));
        builder.AddAction(BuildMarkReadAction(context, threadId, address, subId));
        // Android renders at most three actions. Fresh OTPs retain their existing copy action.
        if (code is null && ThreadProfileActions.CanCall(address))
            builder.AddAction(BuildCallAction(context, threadId, address));
        if (!Gheychi.App.Services.AppPreferences.ShowContentOnLockScreen)
        {
            // Android shows the public version only where the phone's own lock-screen setting hides sensitive content.
            builder.SetVisibility(NotificationCompat.VisibilityPrivate);
            builder.SetPublicVersion(BuildPublicVersion(context, address, shownName));
        }

        var notification = builder.Build();
        if (notification is null)
            return;

        var conversations = ActiveConversationIds(context);
        conversations.Add(id);

        manager.Notify(id, notification);
        if (!bubble)
            ChatBubbles.Unpublish(context, openAddress);
        if (conversations.Count >= MinConversationsForSummary)
            manager.Notify(NotificationIds.SummaryId, BuildSummary(context, conversations.Count));
    }

    internal static string NameOf(Context context, string address) =>
        ConversationReader.ReadContactName(context, address)
        ?? (PhoneNumberNormalizer.IsAlphanumeric(address) ? address : PhoneNumberNormalizer.FormatDisplay(address));

    private static NotificationCompat.MessagingStyle BuildStyle(Context context, string name, string address, List<UnreadMessage> unread)
    {
        static AndroidXPerson PersonOf(string name, string key) => new AndroidXPerson.Builder().SetName(name)!.SetKey(key)!.Build()!;

        var me = new AndroidXPerson.Builder().SetName(LocalizationManager.Instance["Notification_You"])!.Build()!;
        var style = new NotificationCompat.MessagingStyle(me);
        var isGroup = GroupConversation.IsGroup(address);
        if (isGroup)
        {
            style.SetConversationTitle(name);
            style.SetGroupConversation(true);
        }

        // Without a sender Android would show the message as the user's own.
        var people = unread.Select(m => m.Sender).Distinct().ToDictionary(sender => sender, sender =>
            isGroup && sender.Length > 0 ? PersonOf(LtrNumbers.Wrap(NameOf(context, sender)), sender) : PersonOf(name, address));
        foreach (var message in unread)
            style.AddMessage(new NotificationCompat.MessagingStyle.Message(message.Body, message.TimestampMillis, people[message.Sender]));
        return style;
    }

    private static Notification BuildPublicVersion(Context context, string address, string name)
    {
        var builder = new NotificationCompat.Builder(context, NotificationChannels.ChannelFor(context, address));
        builder.SetSmallIcon(SmallIcon(context));
        builder.SetColor(AccentColor);
        builder.SetContentTitle(name);
        builder.SetContentText(LocalizationManager.Instance["Notification_HiddenContent"]);
        builder.SetCategory(NotificationCompat.CategoryMessage);
        return builder.Build()!;
    }

    private static Notification BuildSummary(Context context, int conversations)
    {
        var loc = LocalizationManager.Instance;
        var summary = new NotificationCompat.Builder(context, NotificationIds.ChannelMessages);
        summary.SetSmallIcon(SmallIcon(context));
        summary.SetColor(AccentColor);
        summary.SetContentTitle(loc["Notification_ChannelMessages"]);
        summary.SetContentText(string.Format(loc["Notification_ConversationCount"], conversations));
        summary.SetContentIntent(OpenAppIntent(context));
        summary.SetGroup(NotificationIds.GroupKey);
        summary.SetGroupSummary(true);
        summary.SetGroupAlertBehavior(NotificationCompat.GroupAlertChildren);
        summary.SetAutoCancel(true);
        return summary.Build()!;
    }

    private static PendingIntent? OpenAppIntent(Context context)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(
            context, NotificationIds.SummaryId, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
    }

    internal static PendingIntent? OpenIntent(Context context, long threadId, string address, string name, int subId) =>
        ActivityIntent(context, ChatIntent(context, typeof(MainActivity), threadId, address, name, subId), threadId, PendingIntentFlags.Immutable);

    /// <summary>Opens a conversation in one of the app's activities: the app itself, the small window or a bubble.</summary>
    internal static Intent ChatIntent(Context context, Type activity, long threadId, string address, string name, int subId)
    {
        var intent = new Intent(context, activity);
        intent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);
        intent.PutExtra(NotificationIds.ExtraThreadId, threadId);
        intent.PutExtra(NotificationIds.ExtraAddress, address);
        intent.PutExtra(NotificationIds.ExtraName, name);
        intent.PutExtra(NotificationIds.ExtraSubId, subId);
        return intent;
    }

    internal static PendingIntent? ActivityIntent(Context context, Intent intent, long threadId, PendingIntentFlags mutability) =>
        PendingIntent.GetActivity(
            context,
            NotificationIds.RequestCode(threadId, NotificationIds.PendingSlot.Open),
            intent,
            PendingIntentFlags.UpdateCurrent | mutability);

    private static OtpCode? FreshCode(UnreadMessage message)
    {
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - message.TimestampMillis;
        return age <= OtpDetector.FreshFor.TotalMilliseconds ? TextLinker.FindOtp(message.Body) : null;
    }

    private static NotificationCompat.Action BuildCopyCodeAction(Context context, long threadId, string address, int subId, OtpCode code)
    {
        var intent = ActionIntent(context, NotificationActionReceiver.ActionCopyCode, threadId, address, subId);
        intent.PutExtra(NotificationIds.ExtraCode, code.Code);
        var pending = PendingIntent.GetBroadcast(
            context,
            NotificationIds.RequestCode(threadId, NotificationIds.PendingSlot.CopyCode),
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var label = LocalizationManager.Instance[code.Kind == OtpKind.DynamicPassword ? "Notification_CopyDynamicPassword" : "Notification_CopyCode"];
        var action = new NotificationCompat.Action.Builder(0, label, pending);
        action.SetShowsUserInterface(false);
        return action.Build()!;
    }

    private static NotificationCompat.Action BuildMarkReadAction(Context context, long threadId, string address, int subId)
    {
        var pending = PendingIntent.GetBroadcast(
            context,
            NotificationIds.RequestCode(threadId, NotificationIds.PendingSlot.MarkRead),
            ActionIntent(context, NotificationActionReceiver.ActionMarkRead, threadId, address, subId),
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

        var action = new NotificationCompat.Action.Builder(0, LocalizationManager.Instance["Messages_MarkAsRead"], pending);
        action.SetSemanticAction(NotificationCompat.Action.SemanticActionMarkAsRead);
        action.SetShowsUserInterface(false);
        return action.Build()!;
    }

    private static NotificationCompat.Action BuildReplyAction(Context context, long threadId, string address, int subId, bool mayBeGroup)
    {
        var intent = ActionIntent(context, NotificationActionReceiver.ActionReply, threadId, address, subId);
        intent.PutExtra(NotificationIds.ExtraMayBeGroup, mayBeGroup);
        var label = LocalizationManager.Instance["Notification_Reply"];
        var remoteInput = new AndroidXRemoteInput.Builder(ReplyKey).SetLabel(label)!.Build()!;

        // The system fills the typed text into this intent, so it has to be mutable from Android 12 on.
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
            flags |= PendingIntentFlags.Mutable;

        var pending = PendingIntent.GetBroadcast(
            context,
            NotificationIds.RequestCode(threadId, NotificationIds.PendingSlot.Reply),
            intent,
            flags);

        var action = new NotificationCompat.Action.Builder(0, label, pending);
        action.AddRemoteInput(remoteInput);
        action.SetAllowGeneratedReplies(true);
        action.SetSemanticAction(NotificationCompat.Action.SemanticActionReply);
        action.SetShowsUserInterface(false);
        return action.Build()!;
    }

    private static NotificationCompat.Action BuildCallAction(Context context, long threadId, string address)
    {
        // An activity PendingIntent opens the dialer directly, including from a locked phone.
        // It never places a call or needs CALL_PHONE permission.
        var uri = global::Android.Net.Uri.Parse("tel:" + global::Android.Net.Uri.Encode(address));
        var intent = new Intent(Intent.ActionDial, uri);
        intent.SetFlags(ActivityFlags.NewTask);
        var pending = PendingIntent.GetActivity(context,
            NotificationIds.RequestCode(threadId, NotificationIds.PendingSlot.Open), intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        var action = new NotificationCompat.Action.Builder(0, LocalizationManager.Instance["Profile_Call"], pending);
        action.SetSemanticAction(NotificationCompat.Action.SemanticActionCall);
        action.SetShowsUserInterface(true);
        return action.Build()!;
    }

    private static Intent ActionIntent(Context context, string action, long threadId, string address, int subId)
    {
        var intent = new Intent(context, typeof(NotificationActionReceiver));
        intent.SetAction(action);
        intent.PutExtra(NotificationIds.ExtraThreadId, threadId);
        intent.PutExtra(NotificationIds.ExtraAddress, address);
        intent.PutExtra(NotificationIds.ExtraSubId, subId);
        return intent;
    }

    internal static int SmallIcon(Context context)
    {
        if (_smallIcon == 0)
            _smallIcon = context.Resources?.GetIdentifier("ic_stat_message", "drawable", context.PackageName) ?? 0;

        return _smallIcon != 0 ? _smallIcon : context.ApplicationInfo?.Icon ?? 0;
    }
}
