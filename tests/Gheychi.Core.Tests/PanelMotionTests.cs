using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public class PanelMotionTests
{
    // Two rows with a label of 17 need 248.
    private const double Label = 17;
    private const double Full = 248;

    [Theory]
    [InlineData(300, 680, 300)]   // the keyboard's height
    [InlineData(200, 680, 248)]   // a low keyboard: two rows still fit
    [InlineData(0, 680, 248)]
    [InlineData(420, 560, 330)]   // a tall one leaves the chat its room
    [InlineData(420, 400, 248)]
    [InlineData(200, 368, 248)]
    [InlineData(200, 367, 84)]    // a phone on its side: one row only
    public void ExpandedHeight_IsTheKeyboardsWithinLimits(double keyboard, double available, double expected) =>
        Assert.Equal(expected, PanelMotion.ExpandedHeight(keyboard, available, Label));

    [Fact]
    public void ExpandedHeight_GrowsWithTheLabels() => Assert.Equal(264, PanelMotion.ExpandedHeight(200, 680, 25));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(84, 0)]
    [InlineData(166, 0.5)]
    [InlineData(248, 1)]
    [InlineData(270, 1)]
    public void Progress_RunsFromCollapsedToExpanded(double height, double expected) =>
        Assert.Equal(expected, PanelMotion.Progress(height, Full));

    [Fact]
    public void Progress_OfOneRowOnly_StaysCollapsed() => Assert.Equal(0, PanelMotion.Progress(84, 84));

    [Fact]
    public void HeightOf_EachSize()
    {
        Assert.Equal(0, PanelMotion.HeightOf(PanelSize.Closed, Full));
        Assert.Equal(84, PanelMotion.HeightOf(PanelSize.Collapsed, Full));
        Assert.Equal(248, PanelMotion.HeightOf(PanelSize.Expanded, Full));
    }

    [Theory]
    [InlineData(248, -100, 148)]
    [InlineData(84, 100, 184)]
    [InlineData(84, 164, 248)]
    [InlineData(84, -200, 0)]
    public void Follow_IsOneToOneBelowTheFullHeight(double start, double travel, double expected) =>
        Assert.Equal(expected, PanelMotion.Follow(start, travel, Full));

    [Fact]
    public void Follow_AboveTheFullHeight_GivesLessAndLess()
    {
        var before = Full;
        var step = double.MaxValue;
        for (var travel = 20; travel <= 800; travel += 20)
        {
            var height = PanelMotion.Follow(Full, travel, Full);
            Assert.InRange(height - before, 0, step);
            Assert.InRange(height, Full, Full + 48);
            step = height - before;
            before = height;
        }

        Assert.InRange(PanelMotion.Follow(Full, 20, Full), Full + 2.5, Full + 3);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(300)]
    public void Follow_CaughtAboveTheFullHeight_GoesOnFromThere(double travel)
    {
        var caught = PanelMotion.Follow(Full, travel, Full);
        Assert.Equal(caught, PanelMotion.Follow(caught, 0, Full), 6);
        Assert.Equal(PanelMotion.Follow(Full, travel + 40, Full), PanelMotion.Follow(caught, 40, Full), 6);
        Assert.Equal(Full - 10, PanelMotion.Follow(caught, -travel - 10, Full), 6);
    }

    [Fact]
    public void Arrow_PointsDownThenFlatThenUp()
    {
        Assert.Equal(new PanelArrow(4, 2.5, 14, 9.5, 24), PanelMotion.Arrow(1));
        Assert.Equal(new PanelArrow(4, 6, 14, 6, 24), PanelMotion.Arrow(0.5));
        Assert.Equal(new PanelArrow(4, 9.5, 14, 2.5, 24), PanelMotion.Arrow(0));
    }

    [Fact]
    public void Tiles_AreOneRowOfSix_WhenCollapsed()
    {
        for (var i = 0; i < PanelMotion.TileCount; i++)
            Assert.Equal(new PanelTilePlace(30 + 60 * i, 30, 0.78), PanelMotion.Tile(i, 0, 360, Full, Label));
    }

    [Fact]
    public void Tiles_AreTwoRowsOfThree_WhenExpanded()
    {
        for (var i = 0; i < PanelMotion.TileCount; i++)
            Assert.Equal(new PanelTilePlace(60 + 120 * (i % 3), i < 3 ? 36 : 138, 1), PanelMotion.Tile(i, 1, 360, Full, Label));
    }

    [Fact]
    public void Tiles_ShareTheSpareHeightOfATallPanel()
    {
        Assert.Equal(56, PanelMotion.Tile(0, 1, 360, 308, Label).Y);
        Assert.Equal(178, PanelMotion.Tile(3, 1, 360, 308, Label).Y);
    }

    [Theory]
    [InlineData(320, 17)]
    [InlineData(360, 25)]
    [InlineData(600, 17)]
    public void Tiles_StayInsideThePanel_AndApartAtRest(double width, double label)
    {
        var full = PanelMotion.ExpandedHeight(0, 1000, label);
        for (var step = 0; step <= 20; step++)
        {
            var progress = step / 20.0;
            var height = PanelMotion.CollapsedHeight + (full - PanelMotion.CollapsedHeight) * progress;
            var tiles = Enumerable.Range(0, PanelMotion.TileCount).Select(i => PanelMotion.Tile(i, progress, width, full, label)).ToList();
            var size = PanelMotion.CircleSize * tiles[0].Scale;
            foreach (var one in tiles)
            {
                Assert.InRange(one.X, size / 2, width - size / 2);
                Assert.InRange(one.Y + size, 0, height);
                if (step is 0 or 20)
                    Assert.DoesNotContain(tiles, other => other != one && Math.Abs(one.X - other.X) < size && Math.Abs(one.Y - other.Y) < size);
            }
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.5, 0)]
    [InlineData(0.75, 0.5)]
    [InlineData(1, 1)]
    public void LabelOpacity_IsGoneByHalfway(double progress, double expected) =>
        Assert.Equal(expected, PanelMotion.LabelOpacity(progress));

    [Theory]
    [InlineData(240, 0, PanelSize.Expanded)]
    [InlineData(190, 0, PanelSize.Expanded)]     // a slow drag needs two fifths of the way
    [InlineData(175, 0, PanelSize.Collapsed)]
    [InlineData(220, -600, PanelSize.Collapsed)] // a flick needs less
    [InlineData(240, -3000, PanelSize.Expanded)] // a touch that slipped is no flick
    [InlineData(100, 500, PanelSize.Expanded)]   // turned back on the way
    [InlineData(100, -3000, PanelSize.Collapsed)] // however fast, it stops at one row first
    [InlineData(70, 0, PanelSize.Collapsed)]
    [InlineData(40, 0, PanelSize.Closed)]
    [InlineData(70, -400, PanelSize.Closed)]
    [InlineData(262, 0, PanelSize.Expanded)]     // out of the rubber band
    public void Settle_FromExpanded(double height, double velocity, PanelSize expected) =>
        Assert.Equal(expected, PanelMotion.Settle(height, velocity, PanelSize.Expanded, Full));

    [Theory]
    [InlineData(84, 0, PanelSize.Collapsed)]
    [InlineData(140, 0, PanelSize.Collapsed)]
    [InlineData(155, 0, PanelSize.Expanded)]
    [InlineData(110, 500, PanelSize.Expanded)]
    [InlineData(200, -500, PanelSize.Collapsed)]
    [InlineData(70, 0, PanelSize.Collapsed)]
    [InlineData(45, 0, PanelSize.Closed)]
    [InlineData(70, -400, PanelSize.Closed)]
    [InlineData(45, 500, PanelSize.Collapsed)]
    [InlineData(0, 0, PanelSize.Closed)]
    public void Settle_FromCollapsed(double height, double velocity, PanelSize expected) =>
        Assert.Equal(expected, PanelMotion.Settle(height, velocity, PanelSize.Collapsed, Full));

    [Theory]
    [InlineData(84, 0, false)]
    [InlineData(90, 900, false)]
    [InlineData(70, 0, false)]
    [InlineData(30, 0, true)]
    public void Settle_WithOneRowOnly_KeepsItsSizeOrCloses(double height, double velocity, bool closes)
    {
        foreach (var from in new[] { PanelSize.Collapsed, PanelSize.Expanded })
            Assert.Equal(closes ? PanelSize.Closed : from, PanelMotion.Settle(height, velocity, from, 84));
    }

    [Theory]
    [InlineData(164, 0, 149)]
    [InlineData(-164, 1300, 126)]
    [InlineData(10, 0, 110)]
    [InlineData(300, 0, 220)]
    public void SettleTime_FollowsDistanceAndSpeed(double distance, double velocity, int expected) =>
        Assert.Equal(expected, (int)PanelMotion.SettleTime(distance, velocity).TotalMilliseconds);

    [Fact]
    public void Settling_SlowsDownToTheEnd()
    {
        Assert.Equal(248, PanelMotion.Settling(248, 84, 0));
        Assert.Equal(104.5, PanelMotion.Settling(248, 84, 0.5));
        Assert.Equal(84, PanelMotion.Settling(248, 84, 1));
        Assert.Equal(84, PanelMotion.Settling(248, 84, 1.4));
    }
}
