using Gheychi.Core.Services;

namespace Gheychi.Core.Mms;

/// <summary>How a photo is held in the viewer: its scale over the size that just fits, and how far its middle is from the screen's.</summary>
public readonly record struct PhotoView(double Scale, double X, double Y)
{
    public static readonly PhotoView Fitted = new(1, 0, 0);

    public bool IsZoomed => Scale > 1;
}

/// <summary>
/// The arithmetic of the photo viewer. Every view it returns is one the photo may rest in, so nothing has to spring back when
/// the fingers let go. Points are measured from the middle of the screen; X runs in reading direction, where the next photo is.
/// </summary>
/// <param name="Width">The photo's size when it just fits the screen.</param>
public readonly record struct PhotoZoom(double Width, double Height, double ScreenWidth, double ScreenHeight)
{
    public const double MaxScale = 5;

    private const double TapScale = 2.5;

    /// <summary>Share of the finger's way that the first and the last photo give toward the side where there is no other.</summary>
    private const double Give = 0.25;

    public static PhotoZoom Fit(double photoWidth, double photoHeight, double screenWidth, double screenHeight)
    {
        var scale = photoWidth > 0 && photoHeight > 0 ? Math.Min(screenWidth / photoWidth, screenHeight / photoHeight) : 0;
        return new PhotoZoom(photoWidth * scale, photoHeight * scale, screenWidth, screenHeight);
    }

    /// <summary>The longest side to read a photo at that is not zoomed in.</summary>
    public static int ScreenPixels(double screenWidth, double screenHeight, double density) =>
        (int)Math.Clamp(Math.Ceiling(Math.Max(screenWidth, screenHeight) * density), 1, MmsRows.MaxPixels);

    /// <summary>The view after two fingers went from around <paramref name="fromX"/> to around <paramref name="toX"/> and apart by <paramref name="factor"/>.</summary>
    public PhotoView Pinch(PhotoView view, double factor, double fromX, double fromY, double toX, double toY)
    {
        var scale = Math.Clamp(view.Scale * factor, 1, MaxScale);
        // What was between the fingers stays between them.
        var by = scale / view.Scale;
        return Limit(new PhotoView(scale, toX - (fromX - view.X) * by, toY - (fromY - view.Y) * by));
    }

    public PhotoView Move(PhotoView view, double byX, double byY) => Limit(view with { X = view.X + byX, Y = view.Y + byY });

    /// <summary>A double tap: zooms in on that point, far enough that a long photo fills the screen, or back out.</summary>
    public PhotoView Tap(PhotoView view, double x, double y)
    {
        if (view.IsZoomed || Width <= 0 || Height <= 0)
            return PhotoView.Fitted;

        var filling = Math.Max(ScreenWidth / Width, ScreenHeight / Height);
        return Pinch(view, Math.Max(TapScale, filling), x, y, x, y);
    }

    /// <summary>
    /// Whether a finger that sets out this way moves the photo itself. A sideways one does not when the photo has nothing more
    /// to show on that side: it goes to the next photo.
    /// </summary>
    public bool Holds(PhotoView view, double byX, double byY) =>
        view.IsZoomed && (Math.Abs(byX) <= Math.Abs(byY) || Math.Abs(Move(view, byX, 0).X - view.X) > 0.5);

    /// <summary>How far the photos are moved under a finger that went <paramref name="travel"/>.</summary>
    public static double Swipe(double travel, int index, int count) =>
        IsThere(index + (travel < 0 ? 1 : -1), count) ? travel : travel * Give;

    /// <summary>The photo that is shown after the finger let go.</summary>
    public static int Land(double travel, double velocity, int index, int count, double screenWidth)
    {
        var way = travel < 0 ? 1 : -1;
        return IsThere(index + way, count) && PageSwipeRule.Commits(-way * travel, -way * velocity, screenWidth) ? index + way : index;
    }

    // No edge of the photo comes further in than the screen's, and a side that is shorter than the screen stays in the middle.
    private PhotoView Limit(PhotoView view)
    {
        var x = Math.Max(0, (Width * view.Scale - ScreenWidth) / 2);
        var y = Math.Max(0, (Height * view.Scale - ScreenHeight) / 2);
        return view with { X = Math.Clamp(view.X, -x, x), Y = Math.Clamp(view.Y, -y, y) };
    }

    private static bool IsThere(int index, int count) => index >= 0 && index < count;
}
