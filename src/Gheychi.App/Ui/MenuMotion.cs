using Avalonia.Controls;

namespace Gheychi.App.Ui;

/// <summary>
/// Opens and closes a dropdown menu: a full-screen overlay that closes on a tap outside, holding the menu as its only child.
/// The menu fades in while it drops a few pixels into place, as the message menu of a chat does.
/// </summary>
public static class MenuMotion
{
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(130);

    /// <summary>False while the menu fades out: it is on its way out and takes no taps.</summary>
    public static bool IsOpen(Panel overlay) => overlay.IsVisible && overlay.IsHitTestVisible;

    public static void Open(Panel overlay)
    {
        Bump(overlay);
        var menu = overlay.Children[0];
        overlay.IsHitTestVisible = true;
        overlay.IsVisible = true;
        menu.Opacity = 0;
        _ = OverlayAnimator.FadeAsync(menu, 0, 1, OpenDuration);
        _ = OverlayAnimator.SlideYAsync(menu, -8, 0, OpenDuration, decelerate: true);
    }

    public static async void Close(Panel overlay)
    {
        if (!IsOpen(overlay))
            return;

        var motion = Bump(overlay);
        var menu = overlay.Children[0];
        // Taps during the fade go to the page, not to a menu on its way out.
        overlay.IsHitTestVisible = false;
        await OverlayAnimator.FadeAsync(menu, menu.Opacity, 0, CloseDuration);
        // Opened again while it faded: that open owns it now.
        if (Equals(overlay.Tag, motion))
            overlay.IsVisible = false;
    }

    /// <summary>Hides the menu at once, e.g. when the page under it goes away.</summary>
    public static void Hide(Panel overlay)
    {
        Bump(overlay);
        overlay.IsVisible = false;
    }

    private static int Bump(Panel overlay)
    {
        var motion = (overlay.Tag as int? ?? 0) + 1;
        overlay.Tag = motion;
        return motion;
    }
}
