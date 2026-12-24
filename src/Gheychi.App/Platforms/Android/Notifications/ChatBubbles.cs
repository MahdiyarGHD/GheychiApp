using System.Runtime.Versioning;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Provider;
using AndroidX.Core.App;
using AndroidX.Core.Content.PM;
using AndroidX.Core.Graphics.Drawable;
using Avalonia.Media;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.Theming;
using Gheychi.App.ViewModels;
using AndroidXPerson = AndroidX.Core.App.Person;

namespace Gheychi.App.Platforms.Android.Notifications;

/// <summary>
/// What makes a notification a conversation to Android 11 and later: listed above the other apps' notifications, and
/// able to float as a bubble where the user allows it.
/// </summary>
internal static class ChatBubbles
{
    private const int DesiredHeightDp = 600;

    // An adaptive icon is 108 dp, of which a launcher or a bubble shows the middle 72.
    private const int IconSize = 216;
    private const int IconVisible = 144;

    [SupportedOSPlatformGuard("android30.0")]
    public static bool IsSupported => OperatingSystem.IsAndroidVersionAtLeast(30);

    /// <summary>
    /// Ties the notification to a long-lived shortcut of the conversation. Without one Android sorts it below every
    /// messaging app's notifications, in the shade and in the status bar, however new it is.
    /// </summary>
    /// <param name="shownName">The name as the system should draw it; it replaces the notification's own title.</param>
    /// <param name="bubble">Also lets it be shown as a bubble.</param>
    public static void Attach(
        Context context, NotificationCompat.Builder builder, long threadId, string address, string name, string shownName, int subId, bool bubble)
    {
        if (!IsSupported)
            return;

        try
        {
            var icon = IconCompat.CreateWithAdaptiveBitmap(DrawAvatar(address, name))!;
            // The same id the conversation's own notification channel names.
            var shortcutId = NotificationChannels.ConversationKey(address);
            PublishShortcut(context, shortcutId, icon, threadId, address, name, shownName, subId);
            builder.SetShortcutId(shortcutId);
            if (!bubble)
                return;

            // The system adds to this intent, so it has to be mutable from Android 12 on.
            var pending = MessageNotifier.ActivityIntent(
                context,
                MessageNotifier.ChatIntent(context, typeof(ChatBubbleActivity), threadId, address, name, subId),
                threadId,
                OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Mutable : 0);
            builder.SetBubbleMetadata(new NotificationCompat.BubbleMetadata.Builder(pending, icon).SetDesiredHeight(DesiredHeightDp)!.Build());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Preparing the conversation shortcut failed: {ex}");
        }
    }

    /// <summary>
    /// Takes the conversation's row out of the shade and leaves its bubble open; false when it has no bubble.
    /// </summary>
    public static bool HideNotification(Context context, long threadId)
    {
        if (!IsSupported || context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            return false;

        var id = NotificationIds.ForThread(threadId);
        var posted = (manager.GetActiveNotifications() ?? []).FirstOrDefault(n => n.Id == id && n.Tag is null)?.Notification;
        if (posted?.GetBubbleMetadata() is not { Intent: { } intent, Icon: { } icon } bubble || !posted.Flags.HasFlag(NotificationFlags.Bubble))
            return false;

        if (bubble.IsNotificationSuppressed)
            return true;

        var hidden = new Notification.BubbleMetadata.Builder(intent, icon)
            .SetDesiredHeight(DesiredHeightDp)
            .SetSuppressNotification(true)
            .Build();
        manager.Notify(id, Notification.Builder.RecoverBuilder(context, posted)
            .SetBubbleMetadata(hidden)
            .SetOnlyAlertOnce(true)
            .Build());
        return true;
    }

    /// <summary>Opens Android's bubble setting of the app when it does not let any conversation become a bubble.</summary>
    public static void AskIfBlocked(Context context)
    {
        if (!IsSupported || context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            return;

        var allowed = OperatingSystem.IsAndroidVersionAtLeast(31)
            ? manager.BubblePreference != (int)NotificationBubblePreference.None
            : manager.AreBubblesAllowed();
        if (allowed)
            return;

        var intent = new Intent(Settings.ActionAppNotificationBubbleSettings);
        intent.PutExtra(Settings.ExtraAppPackage, context.PackageName);
        intent.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(intent);
    }

    /// <summary>
    /// Takes the conversation out of the launcher icon's menu once its notification is posted: Android keeps its own copy
    /// for as long as the notification shows.
    /// </summary>
    public static void Unpublish(Context context, string address)
    {
        if (!IsSupported)
            return;

        try
        {
            ShortcutManagerCompat.RemoveDynamicShortcuts(context, [NotificationChannels.ConversationKey(address)]);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Removing the conversation shortcut failed: {ex}");
        }
    }

    /// <summary>The shortcuts are also listed under the app's launcher icon, so they go when bubbles are turned off.</summary>
    public static void RemoveShortcuts(Context context) => ShortcutManagerCompat.RemoveAllDynamicShortcuts(context);

    private static void PublishShortcut(
        Context context, string id, IconCompat icon, long threadId, string address, string name, string shownName, int subId)
    {
        // Android limits how often an app in the background may publish, so a shortcut that is there is left alone.
        if (ShortcutManagerCompat.GetDynamicShortcuts(context)?.Any(s => s.Id == id && s.ShortLabel == shownName) == true)
            return;

        var open = MessageNotifier.ChatIntent(context, typeof(MainActivity), threadId, address, name, subId);
        open.SetAction(Intent.ActionMain);
        var person = new AndroidXPerson.Builder().SetName(shownName)!.SetKey(address)!.SetIcon(icon)!.Build();
        var shortcut = new ShortcutInfoCompat.Builder(context, id)
            .SetShortLabel(shownName)!
            .SetIcon(icon)!
            .SetIntent(open)!
            .SetPerson(person)!
            .SetLongLived(true)!
            .Build();
        ShortcutManagerCompat.PushDynamicShortcut(context, shortcut);
    }

    // The app's own avatar: the contact's photo, or the initial on the conversation's colour.
    private static global::Android.Graphics.Bitmap DrawAvatar(string address, string name)
    {
        var (background, foreground) = AvatarPalette.For(address, name);
        var bitmap = global::Android.Graphics.Bitmap.CreateBitmap(IconSize, IconSize, global::Android.Graphics.Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bitmap);
        canvas.DrawColor(ToAndroid(background));

        using var photo = ContactPhotos.LoadForSystem(address);
        if (photo is not null)
        {
            // Square, over the visible middle; what a round mask leaves outside it is the background.
            var side = Math.Min(photo.Width, photo.Height);
            var left = (photo.Width - side) / 2;
            var top = (photo.Height - side) / 2;
            const int edge = (IconSize - IconVisible) / 2;
            using var from = new global::Android.Graphics.Rect(left, top, left + side, top + side);
            using var to = new global::Android.Graphics.Rect(edge, edge, IconSize - edge, IconSize - edge);
            using var smooth = new Paint(PaintFlags.FilterBitmap | PaintFlags.AntiAlias);
            canvas.DrawBitmap(photo, from, to, smooth);
            return bitmap;
        }

        var initial = ThreadItem.GenerateInitials(name);
        using var paint = new Paint(PaintFlags.AntiAlias) { Color = ToAndroid(foreground), TextSize = 64, TextAlign = Paint.Align.Center };
        paint.SetTypeface(global::Android.Graphics.Typeface.DefaultBold);
        canvas.DrawText(initial.Length > 0 ? initial : "#", IconSize / 2f, IconSize / 2f - (paint.Descent() + paint.Ascent()) / 2, paint);
        return bitmap;
    }

    private static global::Android.Graphics.Color ToAndroid(IBrush brush) =>
        brush is ISolidColorBrush { Color: var c } ? global::Android.Graphics.Color.Argb(c.A, c.R, c.G, c.B) : global::Android.Graphics.Color.Gray;
}
