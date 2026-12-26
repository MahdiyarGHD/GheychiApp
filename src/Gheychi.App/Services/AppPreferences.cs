namespace Gheychi.App.Services;

/// <summary>App-wide choices from the Settings tab.</summary>
public static class AppPreferences
{
    private const string DefaultSubIdKey = "default_sim_sub_id_v1";
    private const string LockScreenContentKey = "notification_lock_screen_content_v1";
    private const string DeliveryNotificationsKey = "notification_delivery_reports_v1";
    private const string SmallWindowKey = "notification_small_window_v1";
    private const string ChatBubblesKey = "notification_bubbles_v1";
    private const string AutoCopyDynamicKey = "otp_auto_copy_dynamic_v1";
    private const string ThemeKey = "app_theme_v1";
    private const string LanguageKey = "app_language_v1";
    private const string CalendarKey = "app_calendar_v1";
    private const string AccentKey = "app_accent_v1";
    private const string AppIconKey = "app_icon_v1";
    private const string SystemThemeKey = "system_theme_applied_v1";
    private const string TextSizeKey = "app_text_size_v1";
    private const string SendDelayKey = "send_delay_seconds_v1";
    private const string CharCounterKey = "char_counter_v1";
    private const string ShowQuickRepliesKey = "quick_replies_shown_v1";
    private const string QuickRepliesKey = "quick_replies_v1";
    private const string ExactAlarmAskedKey = "exact_alarm_asked_v1";
    private const string FolderCountsKey = "folder_counts_v1";
    private const string FolderBarKey = "folder_bar_v1";
    private const string RememberFolderKey = "folder_remember_v1";
    private const string LastFolderKey = "folder_last_v1";
    private const string AttachPanelCollapsedKey = "attach_panel_collapsed_v1";
    private const string MmsAutoDownloadKey = "mms_auto_download_v1";
    private const string MmsDownloadRoamingKey = "mms_download_roaming_v1";
#if SELF_UPDATE
    private const string AutoUpdateCheckKey = "app_update_auto_check_v1";
    private const string UpdateNotifiedTagKey = "app_update_notified_tag_v1";
#endif

    private const string RecentEmojiKey = "emoji_recent_v1";

    public const string LanguageEnglish = "en";
    public const string LanguagePersian = "fa";

    public const string IconGheychi = "gheychi";
    public const string IconSamsung = "samsung";
    public const string IconStock = "stock";
    public const string IconBubble = "bubble";
    public const string IconDots = "dots";
    public const string IconForum = "forum";
    public const string IconLight = "light";

    /// <summary>
    /// The launcher icon picked in Appearance, one of the Icon* ids. A record of the
    /// choice only: what the phone shows is the enabled launcher alias, which Appearance reads from the system.
    /// </summary>
    public static string AppIcon
    {
        get => Preferences.Default.Get(AppIconKey, IconGheychi);
        set => Preferences.Default.Set(AppIconKey, value);
    }

    /// <summary>The emoji picked lately, newest first, separated by spaces (<see cref="Gheychi.Core.Emoji.EmojiRecents"/>).</summary>
    public static string RecentEmoji
    {
        get => Preferences.Default.Get(RecentEmojiKey, string.Empty);
        set => Preferences.Default.Set(RecentEmojiKey, value);
    }

    /// <summary>The SIM a new message starts on; 0 for the first one.</summary>
    public static int DefaultSubId
    {
        get => Preferences.Default.Get(DefaultSubIdKey, 0);
        set => Preferences.Default.Set(DefaultSubIdKey, value);
    }

    /// <summary>Seconds a typed message is held before it is sent, so it can still be undone; 0 sends at once.</summary>
    public static int SendDelaySeconds
    {
        get => Gheychi.Core.Scheduling.SendSchedule.NormalizeDelay(Preferences.Default.Get(SendDelayKey, 0));
        set => Preferences.Default.Set(SendDelayKey, Gheychi.Core.Scheduling.SendSchedule.NormalizeDelay(value));
    }

    /// <summary>The characters left in the current part and the number of parts, above the send button. Off until asked for.</summary>
    public static bool ShowCharCounter
    {
        get => Preferences.Default.Get(CharCounterKey, false);
        set => Preferences.Default.Set(CharCounterKey, value);
    }

    /// <summary>The ready messages in the menu of a held message. Off until asked for.</summary>
    public static bool ShowQuickReplies
    {
        get => Preferences.Default.Get(ShowQuickRepliesKey, false);
        set => Preferences.Default.Set(ShowQuickRepliesKey, value);
    }

    /// <summary>The user's own list as <see cref="Gheychi.Core.Services.QuickReplies"/> stores it; null until it is changed, so the first ones follow the language.</summary>
    public static string? SavedQuickReplies
    {
        get => Preferences.Default.Get<string?>(QuickRepliesKey, null);
        set
        {
            if (value is null)
                Preferences.Default.Remove(QuickRepliesKey);
            else
                Preferences.Default.Set(QuickRepliesKey, value);
        }
    }

    public static string[] QuickReplies =>
        Gheychi.Core.Services.QuickReplies.Parse(SavedQuickReplies ?? Localization.LocalizationManager.Instance["QuickReplies_Default"]);

    /// <summary>Whether the user has been asked to allow exact alarms; the question is not repeated.</summary>
    public static bool ExactAlarmAsked
    {
        get => Preferences.Default.Get(ExactAlarmAskedKey, false);
        set => Preferences.Default.Set(ExactAlarmAskedKey, value);
    }

    /// <summary>The number of unread conversations on each folder tab.</summary>
    public static bool ShowFolderCounts
    {
        get => Preferences.Default.Get(FolderCountsKey, true);
        set => Preferences.Default.Set(FolderCountsKey, value);
    }

    /// <summary>The folder tabs above the inbox. Off hides them without touching the folders.</summary>
    public static bool ShowFolderBar
    {
        get => Preferences.Default.Get(FolderBarKey, true);
        set => Preferences.Default.Set(FolderBarKey, value);
    }

    /// <summary>The inbox opens on the folder it was left on, instead of on All.</summary>
    public static bool RememberLastFolder
    {
        get => Preferences.Default.Get(RememberFolderKey, false);
        set => Preferences.Default.Set(RememberFolderKey, value);
    }

    public static string LastFolderId
    {
        get => Preferences.Default.Get(LastFolderKey, string.Empty);
        set => Preferences.Default.Set(LastFolderKey, value);
    }

    /// <summary>Multimedia messages are downloaded as they arrive; off leaves each one to a tap.</summary>
    public static bool MmsAutoDownload
    {
        get => Preferences.Default.Get(MmsAutoDownloadKey, true);
        set => Preferences.Default.Set(MmsAutoDownloadKey, value);
    }

    /// <summary>The same while roaming, where it can cost extra. Off until asked for.</summary>
    public static bool MmsDownloadRoaming
    {
        get => Preferences.Default.Get(MmsDownloadRoamingKey, false);
        set => Preferences.Default.Set(MmsDownloadRoamingKey, value);
    }

    public static bool ShowContentOnLockScreen
    {
        get => Preferences.Default.Get(LockScreenContentKey, true);
        set => Preferences.Default.Set(LockScreenContentKey, value);
    }

    /// <summary>A notification when a sent message is delivered, or the carrier gives up on it. Off until asked for.</summary>
    public static bool DeliveryNotifications
    {
        get => Preferences.Default.Get(DeliveryNotificationsKey, false);
        set => Preferences.Default.Set(DeliveryNotificationsKey, value);
    }

    /// <summary>A tapped message notification opens the chat in a small window over the app in use, not in Gheychi.</summary>
    public static bool OpenInSmallWindow
    {
        get => Preferences.Default.Get(SmallWindowKey, false);
        set => Preferences.Default.Set(SmallWindowKey, value);
    }

    /// <summary>The size the user last gave the attach panel, which it opens with.</summary>
    public static bool AttachPanelCollapsed
    {
        get => Preferences.Default.Get(AttachPanelCollapsedKey, false);
        set => Preferences.Default.Set(AttachPanelCollapsedKey, value);
    }

    /// <summary>New messages may be shown as Android conversation bubbles (Android 11 and later).</summary>
    public static bool ChatBubbles
    {
        get => Preferences.Default.Get(ChatBubblesKey, false);
        set => Preferences.Default.Set(ChatBubblesKey, value);
    }

#if SELF_UPDATE
    /// <summary>Look for app updates without being asked: when the app opens, and once a day.</summary>
    public static bool AutoUpdateCheck
    {
        get => Preferences.Default.Get(AutoUpdateCheckKey, true);
        set => Preferences.Default.Set(AutoUpdateCheckKey, value);
    }

    /// <summary>The release last announced by a notification, so a version is announced once.</summary>
    public static string UpdateNotifiedTag
    {
        get => Preferences.Default.Get(UpdateNotifiedTagKey, string.Empty);
        set => Preferences.Default.Set(UpdateNotifiedTagKey, value);
    }
#endif

    /// <summary>A bank's dynamic password (رمز پویا) goes to the clipboard as soon as its message arrives. Off until asked for.</summary>
    private const string ChatWallpaperKey = "chat_wallpaper";

    /// <summary>The wallpaper of every chat that has none of its own, as ChatWallpaper stores it.</summary>
    public static string ChatWallpaper
    {
        get => Preferences.Default.Get(ChatWallpaperKey, string.Empty);
        set => Preferences.Default.Set(ChatWallpaperKey, value);
    }

    public static bool AutoCopyDynamicPassword
    {
        get => Preferences.Default.Get(AutoCopyDynamicKey, false);
        set => Preferences.Default.Set(AutoCopyDynamicKey, value);
    }

    public static AppTheme Theme
    {
        get => (AppTheme)Committed.GetInt(ThemeKey, (int)AppTheme.Unspecified);
        set => Committed.Edit()!.PutInt(ThemeKey, (int)value)!.Commit();
    }

    /// <summary>The theme last handed to the system (<see cref="ThemeState.ApplyToSystem"/>); -1 before the first time.</summary>
    public static int SystemTheme
    {
        get => Committed.GetInt(SystemThemeKey, -1);
        set => Committed.Edit()!.PutInt(SystemThemeKey, value)!.Commit();
    }

    /// <summary>The <see cref="Theming.AccentScheme.Id"/> picked in Appearance; empty for the default.</summary>
    public static string Accent
    {
        get => Committed.GetString(AccentKey, string.Empty) ?? string.Empty;
        set => Committed.Edit()!.PutString(AccentKey, value)!.Commit();
    }

    /// <summary>The index into <see cref="Theming.TextScale.Steps"/>; chosen in Appearance.</summary>
    public static int TextSize
    {
        get => Committed.GetInt(TextSizeKey, Theming.TextScale.DefaultStep);
        set => Committed.Edit()!.PutInt(TextSizeKey, value)!.Commit();
    }

    /// <summary><see cref="LanguageEnglish"/>, <see cref="LanguagePersian"/>, or empty to follow the phone.</summary>
    public static string Language
    {
        get => Committed.GetString(LanguageKey, string.Empty) ?? string.Empty;
        set => Committed.Edit()!.PutString(LanguageKey, value)!.Commit();
    }

    /// <summary>The calendar dates are shown in; by default the language's own.</summary>
    public static Gheychi.Core.Services.CalendarChoice Calendar
    {
        get => (Gheychi.Core.Services.CalendarChoice)Committed.GetInt(CalendarKey, (int)Gheychi.Core.Services.CalendarChoice.Language);
        set => Committed.Edit()!.PutInt(CalendarKey, (int)value)!.Commit();
    }

    // Theme, accent, language and calendar are applied by restarting the app, and Preferences writes to disk in the background:
    // the restart would end the process before the choice is saved. These are written synchronously instead.
    private static Android.Content.ISharedPreferences Committed =>
        Android.App.Application.Context.GetSharedPreferences("gheychi_restart_settings", Android.Content.FileCreationMode.Private)!;
}
