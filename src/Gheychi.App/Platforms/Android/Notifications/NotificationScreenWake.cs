using Android.App;
using Android.Content;
using Android.OS;
using Gheychi.App.Services;

namespace Gheychi.App.Platforms.Android.Notifications;

internal static class NotificationScreenWake
{
    public static void TryWake(Context context, string address) => _ = WakeAsync(context, address);

    private static async Task WakeAsync(Context context, string address)
    {
        if (!AppPreferences.WakeScreenOnMessage)
            return;
        try
        {
            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager ||
                manager.CurrentInterruptionFilter != InterruptionFilter.All)
                return;
            if (OperatingSystem.IsAndroidVersionAtLeast(26) &&
                manager.GetNotificationChannel(NotificationChannels.ChannelFor(context, address)) is { } channel &&
                channel.Importance < NotificationImportance.Default)
                return;
            if (context.GetSystemService(Context.PowerService) is not PowerManager power || power.IsInteractive)
                return;

            // A timed screen lock works without opening the inbox or dismissing the keyguard.
            // Android 15+ may deny this to ordinary apps (TURN_SCREEN_ON is privileged/app-op).
            // Honour that restriction; full-screen intents are reserved for calls and alarms.
#pragma warning disable CS0618, CA1422
            using var wake = power.NewWakeLock(WakeLockFlags.ScreenBright | WakeLockFlags.AcquireCausesWakeup,
                context.PackageName + ":incoming-sms");
#pragma warning restore CS0618, CA1422
            if (wake is null)
                return;
            wake.Acquire(3000);
            try
            {
                await Task.Delay(3000).ConfigureAwait(false);
            }
            finally
            {
                if (wake.IsHeld)
                    wake.Release();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Waking the screen was unavailable: {ex}");
        }
    }
}
