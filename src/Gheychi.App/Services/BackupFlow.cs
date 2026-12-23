using System.Globalization;
using Android.Views;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.Ui;
using Gheychi.Core.Backup;
using Gheychi.Core.Services;

namespace Gheychi.App.Services;

/// <summary>The questions, file pickers and messages around backing up and restoring.</summary>
public static class BackupFlow
{
    private static bool _running;

    private static LocalizationManager Loc => LocalizationManager.Instance;

    public static Task BackUpAsync() => RunAsync(BackUpCoreAsync, "Backup_Failed");

    public static Task RestoreAsync() => RunAsync(RestoreCoreAsync, "Restore_Failed");

    private static async Task RunAsync(Func<Task> flow, string failedKey)
    {
        if (_running)
            return;

        _running = true;
        try
        {
            await flow();
        }
        catch (BackupException ex)
        {
            await NoticeAsync(ex.Error switch
            {
                BackupError.NotABackup => "Restore_NotABackup",
                BackupError.NewerVersion => "Restore_NewerVersion",
                _ => "Restore_Damaged"
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Backup or restore failed: {ex}");
            await NoticeAsync(failedKey);
        }
        finally
        {
            _running = false;
        }
    }

    private static Task NoticeAsync(string key) => Dialogs.AlertAsync(Loc["Settings_SectionBackup"], Loc[key], Loc["Spam_Ok"]);

    private static async Task BackUpCoreAsync()
    {
        if (await AskNewPasswordAsync() is not { } password)
            return;

        // Finished before the file is chosen: a backup that fails must not have emptied the file it was to replace.
        var (file, count) = await BusyAsync("Backup_Working", "Backup_WorkingText", async _ =>
        {
            var data = await Get<AppBackup>().CollectAsync();
            return (await Task.Run(() =>
            {
                using var stream = new MemoryStream();
                BackupFile.Write(stream, data, password);
                return stream.ToArray();
            }), data.Messages.Count);
        });

        var name = $"gheychi-{DateTime.Now.ToString("yyyy-MM-dd-HHmm", CultureInfo.InvariantCulture)}.gheychi";
        if (await BackupFiles.PickNewAsync(name) is not { } uri)
            return;

        await BackupFiles.WriteAsync(uri, file);
        await Dialogs.AlertAsync(
            string.Format(Loc["Backup_DoneTitle"], LocalizedNumbers.Number(count)), Loc["Backup_DoneText"], Loc["Spam_Ok"]);
    }

    /// <summary>Empty for a backup without a password, null when the user backed out.</summary>
    private static async Task<string?> AskNewPasswordAsync()
    {
        while (true)
        {
            var password = await AskPasswordAsync("Backup_PasswordTitle", "Backup_PasswordText", "Backup_PasswordHint", required: false);
            if (password is null)
                return null;

            if (string.IsNullOrWhiteSpace(password))
            {
                return await Dialogs.AlertAsync(Loc["Backup_PlainTitle"], Loc["Backup_PlainText"], Loc["Settings_Backup"], Loc["Chat_Cancel"])
                    ? string.Empty
                    : null;
            }

            var again = await AskPasswordAsync("Backup_RepeatTitle", "Backup_RepeatText", "Backup_PasswordHint", required: true);
            if (again is null)
                return null;
            if (again == password)
                return password;

            Toast.Show(Loc["Backup_Mismatch"]);
        }
    }

    private static async Task RestoreCoreAsync()
    {
        var sms = Get<ISmsService>();
        if (!sms.IsDefaultSmsApp() && !await sms.EnsureDefaultSmsAppAsync())
        {
            await NoticeAsync("Restore_NotDefault");
            return;
        }

        if (await BackupFiles.PickExistingAsync() is not { } uri)
            return;

        var file = await BackupFiles.ReadAsync(uri);
        if (await OpenAsync(file) is not { } data)
            return;

        var saved = Get<IDateFormattingService>().FormatDateSeparator(
            DateTimeOffset.FromUnixTimeMilliseconds(data.CreatedAtMs).LocalDateTime, DateTime.Now, CultureInfo.CurrentUICulture);
        if (!await Dialogs.AlertAsync(
                Loc["Restore_ConfirmTitle"],
                string.Format(Loc["Restore_ConfirmText"], LocalizedNumbers.Number(data.Messages.Count), saved),
                Loc["Settings_Restore"], Loc["Chat_Cancel"]))
            return;

        var (added, failed) = await BusyAsync("Restore_Working", "Restore_WorkingText", status => Get<AppBackup>().RestoreAsync(
            data,
            (done, total) => status(string.Format(Loc["Restore_Progress"], LocalizedNumbers.Number(done), LocalizedNumbers.Number(total)))));

        await Dialogs.AlertAsync(
            Loc["Restore_DoneTitle"],
            failed == 0
                ? string.Format(Loc["Restore_DoneText"], LocalizedNumbers.Number(added))
                : string.Format(Loc["Restore_PartText"], LocalizedNumbers.Number(added), LocalizedNumbers.Number(failed)),
            Loc["Settings_Restart"]);
        AppStatus.Restart();
    }

    /// <summary>The backup's contents, asking for its password until it opens; null when the user backed out.</summary>
    private static async Task<BackupData?> OpenAsync(byte[] file)
    {
        if (!BackupFile.IsEncrypted(file))
            return await BusyAsync("Restore_Opening", "Backup_WorkingText", _ => Task.Run(() => BackupFile.Read(file, null)));

        var textKey = "Restore_PasswordText";
        while (await AskPasswordAsync("Restore_PasswordTitle", textKey, "Backup_PasswordHint", required: true) is { } password)
        {
            try
            {
                return await BusyAsync("Restore_Opening", "Backup_WorkingText", _ => Task.Run(() => BackupFile.Read(file, password)));
            }
            catch (BackupException ex) when (ex.Error == BackupError.WrongPassword)
            {
                textKey = "Restore_WrongPassword";
            }
        }

        return null;
    }

    private static Task<string?> AskPasswordAsync(string titleKey, string textKey, string hintKey, bool required) =>
        Sheet.PromptAsync(Loc[titleKey], Loc[textKey], string.Empty, Loc[hintKey], Loc["Backup_Next"], Loc["Chat_Cancel"],
            required: required, password: true);

    // The screen stays on meanwhile: Android may end an app that works in the background with its screen off.
    private static async Task<T> BusyAsync<T>(string titleKey, string textKey, Func<Action<string>, Task<T>> work)
    {
        var window = Platform.CurrentActivity?.Window;
        window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        try
        {
            return await Sheet.BusyAsync(Loc[titleKey], Loc[textKey], work);
        }
        finally
        {
            window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
        }
    }

    private static T Get<T>() where T : class =>
        IPlatformApplication.Current?.Services.GetService<T>() ?? throw new InvalidOperationException($"No {typeof(T).Name}.");
}
