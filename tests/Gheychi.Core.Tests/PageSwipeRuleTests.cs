using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public class PageSwipeRuleTests
{
    [Theory]
    [InlineData(140, 0, false)]
    [InlineData(150, 0, true)]
    [InlineData(90, 300, false)]
    [InlineData(90, 450, true)]
    [InlineData(45, 600, false)]
    [InlineData(45, 900, true)]
    public void FasterSwipe_NeedsLessDistance(double travel, double velocity, bool expected) =>
        Assert.Equal(expected, PageSwipeRule.Commits(travel, velocity, 360));

    [Fact]
    public void TinyMove_NeverCommits() => Assert.False(PageSwipeRule.Commits(30, 5000, 360));

    [Theory]
    [InlineData(330, -450, false)]
    [InlineData(200, -300, true)]
    [InlineData(200, -399, false)]
    public void MovingBack_ReturnsThePage(double travel, double velocity, bool expected) =>
        Assert.Equal(expected, PageSwipeRule.Commits(travel, velocity, 360));

    [Fact]
    public void WidePage_TakesTheSameFlick()
    {
        Assert.True(PageSwipeRule.Commits(90, 900, 900));
        Assert.False(PageSwipeRule.Commits(300, 0, 900));
    }
}
