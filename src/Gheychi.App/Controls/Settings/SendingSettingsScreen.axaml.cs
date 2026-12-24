using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android.Services;
using Gheychi.App.Services;
using Gheychi.App.Ui;
using Gheychi.Core.Scheduling;
using Gheychi.Core.Services;

namespace Gheychi.App.Controls.Settings;

public partial class SendingSettingsScreen : SettingsScreen
{
    private bool _binding;

    public SendingSettingsScreen()
    {
        InitializeComponent();
        ExactRow.IsVisible = OperatingSystem.IsAndroidVersionAtLeast(31);
    }

    public override void OnShown()
    {
        ShowDelay();
        ShowExact();
        _binding = true;
        CharCounterSwitch.IsChecked = AppPreferences.ShowCharCounter;
        QuickRepliesSwitch.IsChecked = AppPreferences.ShowQuickReplies;
        MmsDownloadSwitch.IsChecked = MmsRoamingRow.IsVisible = AppPreferences.MmsAutoDownload;
        MmsRoamingSwitch.IsChecked = AppPreferences.MmsDownloadRoaming;
        _binding = false;
        ShowQuickReplies();
    }

    private void OnCharCounterToggled(object? sender, RoutedEventArgs e)
    {
        if (!_binding)
            AppPreferences.ShowCharCounter = CharCounterSwitch.IsChecked == true;
    }

    private void OnQuickRepliesToggled(object? sender, RoutedEventArgs e)
    {
        if (_binding)
            return;

        AppPreferences.ShowQuickReplies = QuickRepliesSwitch.IsChecked == true;
        ShowQuickReplies();
    }

    private void OnMmsDownloadToggled(object? sender, RoutedEventArgs e)
    {
        if (!_binding)
            AppPreferences.MmsAutoDownload = MmsRoamingRow.IsVisible = MmsDownloadSwitch.IsChecked == true;
    }

    private void OnMmsRoamingToggled(object? sender, RoutedEventArgs e)
    {
        if (!_binding)
            AppPreferences.MmsDownloadRoaming = MmsRoamingSwitch.IsChecked == true;
    }

    private void ShowQuickReplies()
    {
        var replies = AppPreferences.QuickReplies;
        QuickRepliesEditor.IsVisible = AppPreferences.ShowQuickReplies;
        QuickRepliesList.ItemsSource = replies;
        AddQuickReplyRow.IsVisible = replies.Length < QuickReplies.MaxCount;
    }

    private async void OnAddQuickReplyTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (await AskReplyAsync("QuickReplies_Add") is { } added)
                SaveQuickReplies([.. AppPreferences.QuickReplies, added]);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Adding a quick reply failed: {ex}");
        }
    }

    private async void OnQuickReplyTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not string reply)
            return;

        try
        {
            var loc = LocalizationManager.Instance;
            var edit = loc["Folder_Edit"];
            var delete = loc["Chat_Delete"];
            var choice = await Dialogs.ActionSheetAsync(reply, loc["Chat_Cancel"], delete, edit);
            if (choice == delete)
                SaveQuickReplies(AppPreferences.QuickReplies.Where(r => r != reply));
            else if (choice == edit && await AskReplyAsync("Folder_Edit", reply) is { } edited)
                SaveQuickReplies(AppPreferences.QuickReplies.Select(r => r == reply ? edited : r));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing a quick reply failed: {ex}");
        }
    }

    private static Task<string?> AskReplyAsync(string titleKey, string initial = "")
    {
        var loc = LocalizationManager.Instance;
        return Sheet.PromptAsync(loc[titleKey], null, initial, null, loc["Folder_Save"], loc["Chat_Cancel"], QuickReplies.MaxLength, multiline: true);
    }

    private void SaveQuickReplies(IEnumerable<string> replies)
    {
        AppPreferences.SavedQuickReplies = QuickReplies.Serialize(replies);
        ShowQuickReplies();
    }

    private static string DelayLabel(int seconds) => seconds == 0
        ? LocalizationManager.Instance["Settings_SendDelayOff"]
        : string.Format(LocalizationManager.Instance["Settings_SendDelayValue"], seconds);

    private void ShowDelay() => SendDelayValue.Text = DelayLabel(AppPreferences.SendDelaySeconds);

    private void ShowExact()
    {
        var allowed = new ScheduledSendAlarm().CanFireExactly;
        ExactHint.Text = LocalizationManager.Instance[allowed ? "Settings_ExactAlarmsOn" : "Settings_ExactAlarmsOff"];
    }

    private async void OnSendDelayTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            var loc = LocalizationManager.Instance;
            var options = SendSchedule.DelayOptions;
            var labels = options.Select(DelayLabel).ToArray();
            var choice = await Dialogs.ActionSheetAsync(loc["Settings_SendDelay"], loc["Chat_Cancel"], null, labels);
            var index = Array.IndexOf(labels, choice);
            if (index < 0)
                return;

            AppPreferences.SendDelaySeconds = options[index];
            ShowDelay();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Choosing the send delay failed: {ex}");
        }
    }

    private void OnExactAlarmsTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            ScheduledSendAlarm.OpenExactAlarmSettings(Platform.AppContext);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Opening the alarm settings failed: {ex}");
        }
    }
}
