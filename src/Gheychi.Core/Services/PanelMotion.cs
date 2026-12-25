namespace Gheychi.Core.Services;

public enum PanelSize
{
    Closed,

    /// <summary>One row of icons.</summary>
    Collapsed,

    /// <summary>Two rows of icons with their labels.</summary>
    Expanded
}

/// <summary>Where a tile is in the panel: the middle of its top edge, and the scale about that point.</summary>
public readonly record struct PanelTilePlace(double X, double Y, double Scale);

/// <summary>The three points of the panel's arrow, in a box of <see cref="PanelMotion.ArrowWidth"/> by <see cref="PanelMotion.ArrowHeight"/>.</summary>
public readonly record struct PanelArrow(double StartX, double EndsY, double TipX, double TipY, double EndX);

/// <summary>
/// The arithmetic of the attach panel. Everything in it follows from one number, the panel's height, so what is drawn
/// under the finger and what plays after it lets go cannot differ.
/// </summary>
public static class PanelMotion
{
    public const double CollapsedHeight = 84;
    public const int TileCount = 6;
    public const double CircleSize = 56;
    public const double LabelGap = 8;
    public const double ArrowWidth = 28;
    public const double ArrowHeight = 12;

    /// <summary>The most the panel gives above its full height, however far the finger goes.</summary>
    public const double MaxStretch = 48;

    private const int Columns = 3;
    private const double CollapsedTop = 30;
    private const double CollapsedScale = 0.78;
    private const double TopGap = 36;
    private const double RowGap = 21;
    private const double BottomGap = 29;

    /// <summary>Left for the chat and its message box before the panel grows past two rows, with room for a strip of attachments.</summary>
    private const double ChatRoom = 230;

    /// <summary>The least left for them. Where two rows would take from it (a phone on its side), the panel has one row only.</summary>
    private const double LeastChatRoom = 120;

    /// <summary>Share of the finger's way that the panel gives at first above its full height.</summary>
    private const double Give = 0.15;

    private const double ArrowBend = 3.5;

    /// <summary>Slower than this, the panel still settles at this speed, per second.</summary>
    private const double SettleSpeed = 1100;

    /// <param name="keyboardHeight">What the keyboard takes: at the same height the message box does not move when one replaces the other.</param>
    /// <param name="available">What the chat, its message box and the panel share.</param>
    public static double ExpandedHeight(double keyboardHeight, double available, double labelHeight)
    {
        var twoRows = TwoRows(labelHeight);
        return available - LeastChatRoom < twoRows
            ? CollapsedHeight
            : Math.Max(twoRows, Math.Min(keyboardHeight, available - ChatRoom));
    }

    public static double HeightOf(PanelSize size, double expanded) => size switch
    {
        PanelSize.Expanded => expanded,
        PanelSize.Collapsed => CollapsedHeight,
        _ => 0
    };

    /// <summary>0 collapsed (or lower), 1 expanded (or higher). A panel with one row only stays at 0.</summary>
    public static double Progress(double height, double expanded) =>
        expanded <= CollapsedHeight ? 0 : Math.Clamp((height - CollapsedHeight) / (expanded - CollapsedHeight), 0, 1);

    /// <summary>The height under a finger that has moved up by <paramref name="travel"/>: one to one, and a rubber band above the full height.</summary>
    public static double Follow(double start, double travel, double expanded)
    {
        // Caught while it was stretched: counted from the way of the finger that stretches it so far, or it would jump.
        if (start > expanded)
            start = expanded - Math.Log(1 - (start - expanded) / MaxStretch) * MaxStretch / Give;

        var height = start + travel;
        return height <= expanded
            ? Math.Max(0, height)
            : expanded + MaxStretch * (1 - Math.Exp((expanded - height) * Give / MaxStretch));
    }

    /// <summary>Down when expanded, flat halfway, up when collapsed.</summary>
    public static PanelArrow Arrow(double progress)
    {
        var bend = Mix(-ArrowBend, ArrowBend, progress);
        return new PanelArrow(4, ArrowHeight / 2 - bend, ArrowWidth / 2, ArrowHeight / 2 + bend, ArrowWidth - 4);
    }

    /// <summary>A tile on its way between one row of six and two rows of three. X runs in reading direction.</summary>
    public static PanelTilePlace Tile(int index, double progress, double width, double expanded, double labelHeight)
    {
        // What a keyboard taller than two rows leaves over is shared by the gaps above, between and below them.
        var spare = Math.Max(0, expanded - TwoRows(labelHeight)) / 3;
        var row = index / Columns;
        var y = TopGap + spare + row * (CircleSize + LabelGap + labelHeight + RowGap + spare);
        return new PanelTilePlace(
            Mix(width * (index + 0.5) / TileCount, width * (index % Columns + 0.5) / Columns, progress),
            Mix(CollapsedTop, y, progress),
            Mix(CollapsedScale, 1, progress));
    }

    /// <summary>The labels are gone by halfway, before the tiles of two rows get close to each other.</summary>
    public static double LabelOpacity(double progress) => Math.Max(0, progress * 2 - 1);

    /// <summary>Where the panel goes when the finger lets go of it.</summary>
    /// <param name="velocity">Upward speed of the finger, per second.</param>
    /// <param name="from">The size it was dragged from.</param>
    public static PanelSize Settle(double height, double velocity, PanelSize from, double expanded)
    {
        // A panel with one row only keeps the size it was given: it has two rows again when there is room for them.
        var way = expanded - CollapsedHeight;
        if (height < CollapsedHeight || way == 0)
        {
            return PageSwipeRule.Commits(CollapsedHeight - height, -velocity, CollapsedHeight) ? PanelSize.Closed
                : way == 0 ? from : PanelSize.Collapsed;
        }

        if (from == PanelSize.Expanded)
            return PageSwipeRule.Commits(expanded - height, -velocity, way) ? PanelSize.Collapsed : PanelSize.Expanded;

        return PageSwipeRule.Commits(height - CollapsedHeight, velocity, way) ? PanelSize.Expanded : PanelSize.Collapsed;
    }

    public static TimeSpan SettleTime(double distance, double velocity) =>
        TimeSpan.FromMilliseconds(Math.Clamp(Math.Abs(distance) / Math.Max(Math.Abs(velocity), SettleSpeed) * 1000, 110, 220));

    /// <summary>The height after <paramref name="share"/> of the time it takes to settle: fast at first, then slowing down.</summary>
    public static double Settling(double from, double to, double share) => Mix(from, to, 1 - Math.Pow(1 - Math.Clamp(share, 0, 1), 3));

    private static double TwoRows(double labelHeight) => TopGap + RowGap + BottomGap + 2 * (CircleSize + LabelGap + labelHeight);

    private static double Mix(double from, double to, double share) => from + (to - from) * share;
}
