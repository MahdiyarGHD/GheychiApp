using Gheychi.App.Theming;
using Gheychi.App.ViewModels;
using Gheychi.Core.Backup;
using Gheychi.Core.Folders;
using Gheychi.Core.Models;
using Gheychi.Core.Services;
using Gheychi.Core.Spam;

namespace Gheychi.App.Services;

/// <summary>Collects what a backup holds from the phone, and puts a backup back.</summary>
public sealed class AppBackup(
    ISmsService sms,
    IMessageMetadataRepository marks,
    IPinStore pins,
    PreferencesFolderStore folders,
    IDraftStore drafts,
    IBlockedSenders blocked,
    ITrustedSenders trusted,
    ISpamSettings spam)
{
    // SQLite takes a limited number of values in one query.
    private const int MarksPerQuery = 500;

    public Task<BackupData> CollectAsync() => Task.Run(async () =>
    {
        var stored = await sms.GetAllMessagesAsync();
        var known = await LoadMarksAsync(stored.Select(s => s.Id));
        var addresses = BackupMerge.ThreadAddresses(stored);
        // A backup names a conversation by one number, which a group does not have: it would come back as that of one member.
        foreach (var group in (await sms.GetThreadsAsync()).Where(t => t.Address.Contains(';')))
            addresses.Remove(group.ThreadId);
        List<string> AddressesOf(IEnumerable<long> threadIds) =>
            threadIds.Where(addresses.ContainsKey).Select(id => addresses[id]).ToList();

        return new BackupData(
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            stored.Select(s => known.TryGetValue(s.Id, out var mark)
                ? s.Message with { Starred = mark.IsStarred, Reaction = mark.Reaction, ReactionFromMe = mark.ReactionFromMe }
                : s.Message).ToList(),
            AddressesOf(pins.GetOrder()),
            AddressesOf(MessagesViewModel.GetArchivedThreadIds()),
            folders.Folders.Select(f => new BackupFolder(f.Id, f.Name, f.IconKey, f.Smart, AddressesOf(folders.Members(f.Id)))).ToList(),
            // Attachments are not in a backup.
            drafts.GetAll().Where(d => !string.IsNullOrWhiteSpace(d.Text) && !d.Address.Contains(';')).Select(d => new BackupDraft(d.Address, d.Name, d.Text, d.DateMs)).ToList(),
            blocked.GetAll(),
            trusted.GetAll(),
            ReadSettings());
    });

    /// <summary>
    /// Adds what the phone does not have, then replaces the settings; the app has to be restarted after it.
    /// <paramref name="progress"/> gets the messages added so far and their total. Safe to run again after it was cut short.
    /// </summary>
    public Task<(int Added, int Failed)> RestoreAsync(BackupData data, Action<int, int> progress) => Task.Run(async () =>
    {
        var phone = await sms.GetAllMessagesAsync();
        var missing = BackupMerge.Missing(phone, data.Messages);
        var failed = 0;
        if (missing.Count > 0)
        {
            await sms.RestoreBackupAsync(missing, done => progress(done, missing.Count));
            phone = await sms.GetAllMessagesAsync();
            failed = BackupMerge.Missing(phone, missing).Count;
        }

        await RestoreMarksAsync(BackupMerge.Marks(phone, data.Messages));
        await RestoreConversationsAsync(data);

        foreach (var sender in data.Blocked)
            blocked.SetBlocked(sender, true);
        foreach (var sender in data.Trusted)
            trusted.SetTrusted(sender, true);

        await MainThread.InvokeOnMainThreadAsync(() => ApplySettings(data.Settings));
        Preferences.Default.Flush();
        return (missing.Count - failed, failed);
    });

    private async Task<Dictionary<long, MessageMetadata>> LoadMarksAsync(IEnumerable<long> messageIds)
    {
        var found = new Dictionary<long, MessageMetadata>();
        foreach (var ids in messageIds.Chunk(MarksPerQuery))
        {
            foreach (var (id, mark) in await marks.GetForMessagesAsync(ids))
                found[id] = mark;
        }

        return found;
    }

    private async Task RestoreMarksAsync(List<(StoredSms Row, BackupMessage Message)> marked)
    {
        var known = await LoadMarksAsync(marked.Select(m => m.Row.Id));
        foreach (var (row, message) in marked)
        {
            var mark = known.GetValueOrDefault(row.Id);
            if (message.Starred && mark is not { IsStarred: true })
                await marks.SetStarredAsync(row.Id, row.ThreadId, true);
            if (message.Reaction is { } reaction && mark?.Reaction is null)
                await marks.SetReactionAsync(row.Id, row.ThreadId, reaction, message.ReactionFromMe);
        }
    }

    private async Task RestoreConversationsAsync(BackupData data)
    {
        var threads = await sms.FindThreadsAsync(data.Pinned
            .Concat(data.Archived)
            .Concat(data.Folders.SelectMany(f => f.Addresses))
            .Concat(data.Drafts.Select(d => d.Address)));
        long ThreadOf(string address) => threads.GetValueOrDefault(PhoneNumberNormalizer.ToLookupKey(address));
        List<long> ThreadsOf(IEnumerable<string> addresses) => addresses.Select(ThreadOf).Where(id => id > 0).ToList();

        pins.SetOrder([.. pins.GetOrder(), .. ThreadsOf(data.Pinned)]);
        MessagesViewModel.AddArchived(ThreadsOf(data.Archived));
        folders.Merge(data.Folders
            .Select(f => (new Folder(f.Id, f.Name, f.IconKey, f.Smart), (IReadOnlyCollection<long>)ThreadsOf(f.Addresses)))
            .ToList());

        foreach (var draft in data.Drafts)
        {
            if (ThreadOf(draft.Address) is > 0 and var threadId && drafts.Get(threadId) is null)
                drafts.Save(new MessageDraft(threadId, draft.Address, draft.Name, 0, draft.Text, draft.DateMs));
        }
    }

    private BackupSettings ReadSettings() => new()
    {
        Theme = (int)AppPreferences.Theme,
        Accent = AppPreferences.Accent,
        TextSize = AppPreferences.TextSize,
        Language = AppPreferences.Language,
        Calendar = (int)AppPreferences.Calendar,
        ShowContentOnLockScreen = AppPreferences.ShowContentOnLockScreen,
        DeliveryNotifications = AppPreferences.DeliveryNotifications,
        OpenInSmallWindow = AppPreferences.OpenInSmallWindow,
        ChatBubbles = AppPreferences.ChatBubbles,
        AutoCopyDynamicPassword = AppPreferences.AutoCopyDynamicPassword,
        SendDelaySeconds = AppPreferences.SendDelaySeconds,
        ShowCharCounter = AppPreferences.ShowCharCounter,
        ShowQuickReplies = AppPreferences.ShowQuickReplies,
        QuickReplies = AppPreferences.SavedQuickReplies,
        MmsAutoDownload = AppPreferences.MmsAutoDownload,
        MmsDownloadRoaming = AppPreferences.MmsDownloadRoaming,
        ShowFolderCounts = AppPreferences.ShowFolderCounts,
        ShowFolderBar = AppPreferences.ShowFolderBar,
        RememberLastFolder = AppPreferences.RememberLastFolder,
#if SELF_UPDATE
        AutoUpdateCheck = AppPreferences.AutoUpdateCheck,
#endif
        SpamEnabled = spam.Enabled,
        SpamThreshold = spam.Threshold,
        SpamRetentionDays = spam.RetentionDays,
        SpamDigestEnabled = SpamDigestPreferences.Enabled,
        SpamDigestMinute = SpamDigestPreferences.MinuteOfDay
    };

    // The preferences clamp the numbers and fall back from an unknown accent or text size; the rest is checked here.
    private void ApplySettings(BackupSettings saved)
    {
        if (saved.Theme is { } theme && Enum.IsDefined((AppTheme)theme))
        {
            AppPreferences.Theme = (AppTheme)theme;
            ThemeState.ApplyToSystem((AppTheme)theme);
        }

        if (saved.Accent is { } accent)
            AppPreferences.Accent = accent;
        if (saved.TextSize is { } textSize)
            AppPreferences.TextSize = textSize;
        if (saved.Language is "" or AppPreferences.LanguageEnglish or AppPreferences.LanguagePersian)
            AppPreferences.Language = saved.Language;
        if (saved.Calendar is { } calendar && Enum.IsDefined((CalendarChoice)calendar))
            AppPreferences.Calendar = (CalendarChoice)calendar;

        AppPreferences.ShowContentOnLockScreen = saved.ShowContentOnLockScreen ?? AppPreferences.ShowContentOnLockScreen;
        AppPreferences.DeliveryNotifications = saved.DeliveryNotifications ?? AppPreferences.DeliveryNotifications;
        AppPreferences.OpenInSmallWindow = saved.OpenInSmallWindow ?? AppPreferences.OpenInSmallWindow;
        AppPreferences.ChatBubbles = saved.ChatBubbles ?? AppPreferences.ChatBubbles;
        AppPreferences.AutoCopyDynamicPassword = saved.AutoCopyDynamicPassword ?? AppPreferences.AutoCopyDynamicPassword;
        AppPreferences.SendDelaySeconds = saved.SendDelaySeconds ?? AppPreferences.SendDelaySeconds;
        AppPreferences.ShowCharCounter = saved.ShowCharCounter ?? AppPreferences.ShowCharCounter;
        AppPreferences.ShowQuickReplies = saved.ShowQuickReplies ?? AppPreferences.ShowQuickReplies;
        AppPreferences.SavedQuickReplies = saved.QuickReplies ?? AppPreferences.SavedQuickReplies;
        AppPreferences.MmsAutoDownload = saved.MmsAutoDownload ?? AppPreferences.MmsAutoDownload;
        AppPreferences.MmsDownloadRoaming = saved.MmsDownloadRoaming ?? AppPreferences.MmsDownloadRoaming;
        AppPreferences.ShowFolderCounts = saved.ShowFolderCounts ?? AppPreferences.ShowFolderCounts;
        AppPreferences.ShowFolderBar = saved.ShowFolderBar ?? AppPreferences.ShowFolderBar;
        AppPreferences.RememberLastFolder = saved.RememberLastFolder ?? AppPreferences.RememberLastFolder;
#if SELF_UPDATE
        AppPreferences.AutoUpdateCheck = saved.AutoUpdateCheck ?? AppPreferences.AutoUpdateCheck;
#endif
        spam.Enabled = saved.SpamEnabled ?? spam.Enabled;
        spam.Threshold = saved.SpamThreshold ?? spam.Threshold;
        spam.RetentionDays = saved.SpamRetentionDays ?? spam.RetentionDays;
        SpamDigestPreferences.Enabled = saved.SpamDigestEnabled ?? SpamDigestPreferences.Enabled;
        SpamDigestPreferences.MinuteOfDay = saved.SpamDigestMinute ?? SpamDigestPreferences.MinuteOfDay;
    }
}
