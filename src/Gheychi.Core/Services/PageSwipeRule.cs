namespace Gheychi.Core.Services;

/// <summary>
/// Decides, when the finger lets go of a page, whether the page goes where it was being swiped or back where it was.
/// Distance and speed count together: the faster the finger, the shorter the swipe that is enough.
/// </summary>
public static class PageSwipeRule
{
    /// <summary>Share of the page a slow swipe has to cover.</summary>
    private const double CommitShare = 0.4;

    /// <summary>A shorter swipe never counts, however fast: it is a tap or a scroll that slipped.</summary>
    private const double MinShare = 0.1;

    /// <summary>The page is judged by where the finger's speed would carry it in this time.</summary>
    private const double CarrySeconds = 0.15;

    /// <summary>A finger moving back at this speed always returns the page.</summary>
    private const double ReturnSpeed = 400;

    /// <summary>Flicks are as short on a tablet or a turned phone as on an upright phone, so they are measured against a phone's width.</summary>
    private const double MaxFlickWidth = 400;

    /// <param name="travel">Distance swiped, positive in the direction of the swipe.</param>
    /// <param name="velocity">Speed when the finger let go, per second, positive in the direction of the swipe.</param>
    public static bool Commits(double travel, double velocity, double pageWidth)
    {
        var flickWidth = Math.Min(pageWidth, MaxFlickWidth);
        if (travel < MinShare * flickWidth || velocity <= -ReturnSpeed)
            return false;

        return travel / pageWidth + velocity * CarrySeconds / flickWidth > CommitShare;
    }
}
