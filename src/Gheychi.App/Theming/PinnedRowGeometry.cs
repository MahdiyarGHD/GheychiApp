namespace Gheychi.App.Theming;

/// <summary>Slots of a pinned list whose single- and two-line conversations have different heights.</summary>
public static class PinnedRowGeometry
{
    public static double TargetTop(IReadOnlyList<double> tops, IReadOnlyList<double> heights, int from, int to) =>
        tops[to] + (to > from ? heights[to] - heights[from] : 0);

    public static int NearestTarget(IReadOnlyList<double> tops, IReadOnlyList<double> heights, int from,
        double top, IReadOnlyList<int> candidates) => candidates.MinBy(to => Math.Abs(TargetTop(tops, heights, from, to) - top));
}
