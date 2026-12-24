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
        BubblesRow.IsVisible = BubblesDivider.IsVisible = ChatBubbles.IsSupported;
    }

    public override void OnShown()
    {
        _binding = true;
        LockScreenSwitch.IsChecked = AppPreferences.ShowContentOnLockScreen;
        DeliverySwitch.IsChecked = AppPreferences.DeliveryNotifications;
        SmallWindowSwitch.IsChecked = AppPreferences.OpenInSmallWindow;
        BubblesSwitch.IsChecked = AppPreferences.ChatBubbles;
        _binding = false;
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

    private void OnSmallWindowToggled(object? sender, RoutedEventArgs e)
    {
        if (!_binding)
            AppPreferences.OpenInSmallWindow = SmallWindowSwitch.IsChecked == true;
    }

    private void OnBubblesToggled(object? sender, RoutedEventArgs e)
    {
        if (_binding)
            return;

        AppPreferences.ChatBubbles = BubblesSwitch.IsChecked == true;
        try
        {
            if (AppPreferences.ChatBubbles)
                ChatBubbles.AskIfBlocked(Platform.AppContext);
            else
                ChatBubbles.RemoveShortcuts(Platform.AppContext);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the bubbles failed: {ex}");
        }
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
