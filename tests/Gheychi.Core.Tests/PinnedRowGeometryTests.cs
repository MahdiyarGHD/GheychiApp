using Gheychi.App.Theming;
using Xunit;
namespace Gheychi.Core.Tests;
public class PinnedRowGeometryTests
{
    [Theory]
    [InlineData(0, 2, 147)]
    [InlineData(1, 2, 128)]
    [InlineData(2, 0, 0)]
    [InlineData(2, 1, 64)]
    public void Unequal_rows_settle_into_the_new_slot(int from, int to, double expected) =>
        Assert.Equal(expected, PinnedRowGeometry.TargetTop([0, 64, 147], [64, 83, 64], from, to));

    [Fact]
    public void Drag_targets_only_realized_rows() =>
        Assert.Equal(1, PinnedRowGeometry.NearestTarget([0, 64, 147, 211], [64, 83, 64, 64], 1, 0, [1, 2, 3]));
}
