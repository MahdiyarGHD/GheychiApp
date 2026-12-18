using Avalonia.Input;
using Avalonia.Interactivity;
using Gheychi.App.Platforms.Android.Notifications;
using Gheychi.App.Services;

namespace Gheychi.App.Controls.Settings;

public partial class NotificationSettingsScreen : SettingsScreen
{
    private bool _binding;

    public NotificationSettingsScreen()
    {
        InitializeComponent();
    }

    public override void OnShown()
    {
        _binding = true;
        LockScreenSwitch.IsChecked = AppPreferences.ShowContentOnLockScreen;
        DeliverySwitch.IsChecked = AppPreferences.DeliveryNotifications;
        WakeScreenSwitch.IsChecked = AppPreferences.WakeScreenOnMessage;
        ShowNotificationIcon();
        _binding = false;
    }

    private void ShowNotificationIcon()
    {
        var segments = new[] { NotificationApp, NotificationMessage, NotificationSamsung, NotificationBubble };
        SettingsUi.Select(segments, segments.FirstOrDefault(s => (string?)s.Tag == AppPreferences.NotificationIcon) ?? NotificationMessage);
    }

    private void OnNotificationIconTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Avalonia.Controls.Border { Tag: string icon })
        {
            AppPreferences.NotificationIcon = icon;
            ShowNotificationIcon();
        }
    }

    private void OnWakeScreenToggled(object? sender, RoutedEventArgs e)
    {
        if (!_binding)
            AppPreferences.WakeScreenOnMessage = WakeScreenSwitch.IsChecked == true;
    }

    private void OnLockScreenToggled(object? sender, RoutedEventArgs e)
    {
        if (!_binding)
            AppPreferences.ShowContentOnLockScreen = LockScreenSwitch.IsChecked == true;
    }

    private void OnDeliveryToggled(object? sender, RoutedEventArgs e)
    {
        if (!_binding)
            AppPreferences.DeliveryNotifications = DeliverySwitch.IsChecked == true;
    }

    private void OnSystemSettingsTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            NotificationChannels.OpenAppSettings(Platform.AppContext);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Opening notification settings failed: {ex}");
        }
    }
}
