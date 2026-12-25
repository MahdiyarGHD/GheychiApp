using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public class PhotoZoomTests
{
    private const double Width = 360;
    private const double Height = 720;

    // 360 x 270 when it fits: bars above and below.
    private static readonly PhotoZoom Landscape = PhotoZoom.Fit(4000, 3000, Width, Height);

    [Theory]
    [InlineData(4000, 3000, 360, 270)]
    [InlineData(1000, 4000, 180, 720)]
    [InlineData(36, 72, 360, 720)]     // a tiny one is enlarged
    [InlineData(0, 100, 0, 0)]
    public void Fit_IsTheLargestThatShowsAll(double width, double height, double fittedWidth, double fittedHeight)
    {
        var fit = PhotoZoom.Fit(width, height, Width, Height);
        Assert.Equal((fittedWidth, fittedHeight), (fit.Width, fit.Height));
    }

    [Theory]
    [InlineData(360, 740, 3, 2220)]
    [InlineData(740, 360, 3, 2220)]
    [InlineData(1200, 2000, 3, 4096)]
    [InlineData(0, 0, 3, 1)]
    public void ScreenPixels_IsTheScreensLongSideWithinTheLimit(double width, double height, double density, int expected) =>
        Assert.Equal(expected, PhotoZoom.ScreenPixels(width, height, density));

    [Fact]
    public void Pinch_KeepsWhatIsBetweenTheFingers()
    {
        // In the photo's own measure: the same point before and after, although the fingers moved.
        var before = new PhotoView(3, 20, -10);
        var after = Landscape.Pinch(before, 1.4, 50, 30, 60, 25);

        Assert.Equal(4.2, after.Scale, 9);
        Assert.Equal((50 - before.X) / before.Scale, (60 - after.X) / after.Scale, 9);
        Assert.Equal((30 - before.Y) / before.Scale, (25 - after.Y) / after.Scale, 9);
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(0)]
    public void Pinch_NeverGetsSmallerThanTheScreen(double factor) =>
        Assert.Equal(PhotoView.Fitted, Landscape.Pinch(new PhotoView(2, 100, 0), factor, 90, 40, 90, 40));

    [Fact]
    public void Pinch_StopsAtTheLargestScale() =>
        Assert.Equal(PhotoZoom.MaxScale, Landscape.Pinch(PhotoView.Fitted, 100, 0, 0, 0, 0).Scale);

    [Fact]
    public void Move_StopsAtThePhotosEdges()
    {
        // 1080 x 810 at 3: 360 to each side, 45 up and down.
        var view = Landscape.Move(new PhotoView(3, 0, 0), 1000, -1000);
        Assert.Equal(new PhotoView(3, 360, -45), view);
        Assert.Equal(new PhotoView(3, -360, 45), Landscape.Move(view, -2000, 2000));
    }

    [Fact]
    public void Move_KeepsAShortSideInTheMiddle() =>
        // 720 x 540 at 2: still lower than the screen.
        Assert.Equal(new PhotoView(2, 30, 0), Landscape.Move(new PhotoView(2, 0, 0), 30, 200));

    [Fact]
    public void Tap_ZoomsInOnThePointAndBack()
    {
        var zoomed = Landscape.Tap(PhotoView.Fitted, 60, 0);
        Assert.True(zoomed.IsZoomed);
        Assert.Equal(60 / PhotoView.Fitted.Scale, (60 - zoomed.X) / zoomed.Scale, 9);
        Assert.Equal(PhotoView.Fitted, Landscape.Tap(zoomed, -100, 40));
    }

    [Fact]
    public void Tap_FillsTheScreenWithALongPhoto()
    {
        // 90 x 720 when it fits.
        var fit = PhotoZoom.Fit(500, 4000, Width, Height);
        Assert.Equal(4, fit.Tap(PhotoView.Fitted, 0, 0).Scale);
    }

    [Fact]
    public void Tap_OnAPhotoThatIsNotThere_DoesNothing() =>
        Assert.Equal(PhotoView.Fitted, PhotoZoom.Fit(0, 0, Width, Height).Tap(PhotoView.Fitted, 10, 10));

    [Fact]
    public void Holds_UntilTheEdgeIsReached()
    {
        var middle = new PhotoView(3, 0, 0);
        var atItsEnd = Landscape.Move(middle, -1000, 0);

        Assert.True(Landscape.Holds(middle, -10, 0));
        Assert.False(Landscape.Holds(atItsEnd, -10, 2));
        Assert.True(Landscape.Holds(atItsEnd, 10, 2));
        Assert.True(Landscape.Holds(atItsEnd, -3, 10));
        Assert.False(Landscape.Holds(PhotoView.Fitted, -10, 0));
        Assert.False(Landscape.Holds(PhotoView.Fitted, 0, 10));
    }

    [Theory]
    [InlineData(-100, 1, 3, -100)]
    [InlineData(100, 1, 3, 100)]
    [InlineData(-100, 2, 3, -25)]
    [InlineData(100, 0, 3, 25)]
    [InlineData(100, 0, 1, 25)]
    public void Swipe_GivesLessWhereThereIsNoOther(double travel, int index, int count, double expected) =>
        Assert.Equal(expected, PhotoZoom.Swipe(travel, index, count));

    [Theory]
    [InlineData(-200, 0, 1, 2)]       // slow and far
    [InlineData(200, 0, 1, 0)]
    [InlineData(-60, -1500, 1, 2)]    // short and fast
    [InlineData(-60, 0, 1, 1)]
    [InlineData(-200, 900, 1, 1)]     // thrown back
    [InlineData(-300, -2000, 2, 2)]   // nothing after the last
    [InlineData(300, 2000, 0, 0)]
    public void Land_GoesByWayAndSpeed(double travel, double velocity, int index, int expected) =>
        Assert.Equal(expected, PhotoZoom.Land(travel, velocity, index, 3, Width));
}
