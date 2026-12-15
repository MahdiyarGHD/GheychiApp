namespace Gheychi.App.Theming;

/// <summary>Section geometry shared by the virtualized inbox and its visible-row preloader.</summary>
public readonly record struct InboxSections(bool First, bool Last, bool Gap)
{
    public static InboxSections At(IReadOnlyList<bool> pinned, int index) => new(
        index == 0 || pinned[index - 1] != pinned[index],
        index == pinned.Count - 1 || pinned[index + 1] != pinned[index],
        pinned[index] && index < pinned.Count - 1 && !pinned[index + 1]);

    public static int IndexAt(double offset, double rowHeight, int pinnedCount, int totalCount, bool grouped)
    {
        var sectionEnd = pinnedCount * rowHeight;
        if (grouped && pinnedCount > 0 && pinnedCount < totalCount && offset >= sectionEnd)
            offset = Math.Max(sectionEnd, offset - 16);
        return (int)(Math.Max(0, offset) / rowHeight);
    }
}
