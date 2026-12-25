namespace Gheychi.Core.Mms;

/// <param name="Bytes">For a photo, what it takes at the smallest useful size; for everything else, its size.</param>
public sealed record MmsFitItem(long Bytes, bool IsPhoto);

/// <param name="Items">Indexes of the items, in their order. Empty for the text alone.</param>
/// <param name="PhotoBudget">Bytes each photo of the message may take; 0 without photos.</param>
public sealed record MmsFitMessage(IReadOnlyList<int> Items, int PhotoBudget);

/// <param name="TooBigItem">The first item no message can hold, and then there are no messages; -1 when all fit.</param>
public sealed record MmsFitResult(IReadOnlyList<MmsFitMessage> Messages, int TooBigItem = -1);

/// <summary>Spreads attachments over as few messages as the carrier's size limit allows, in their order.</summary>
public static class MmsFit
{
    /// <summary>How many items can be attached at once.</summary>
    public const int MaxItems = 10;

    /// <summary>A photo is made smaller than this only when it is the one item of its message and still does not fit.</summary>
    public const int MinPhotoLongSide = 1024;

    /// <summary>Set aside for the headers of one item, without its name, and its line in the layout.</summary>
    public const int PartOverheadBytes = 256;

    /// <summary>Set aside for the message's own headers and the frame of its layout.</summary>
    public const int MessageOverheadBytes = 1024;

    /// <param name="textBytes">The text, which goes with the first message.</param>
    public static MmsFitResult Plan(IReadOnlyList<MmsFitItem> items, int textBytes, int maxMessageBytes)
    {
        long whole = maxMessageBytes - MessageOverheadBytes;
        var room = whole - textBytes;
        var messages = new List<MmsFitMessage>();
        List<int> current = [];

        for (var i = 0; i < items.Count; i++)
        {
            if (!items[i].IsPhoto && items[i].Bytes > whole - PartOverheadBytes)
                return new MmsFitResult([], i);

            if (HasContent() && !Fits([.. current, i]))
            {
                Close();
                current = [];
                room = whole;
            }

            current.Add(i);
        }

        if (HasContent())
            Close();
        return new MmsFitResult(messages);

        // Only the first message has less than the whole room, for the text it carries.
        bool HasContent() => current.Count > 0 || room < whole;

        void Close() => messages.Add(new MmsFitMessage(current, current.Exists(i => items[i].IsPhoto) ? (int)PhotoShare(current) : 0));

        bool Fits(List<int> indexes) =>
            PhotoShare(indexes) >= indexes.Max(i => items[i].IsPhoto ? Floor(items[i].Bytes, indexes.Count == 1) : 0);

        // What each photo may take once the files have theirs; without photos, what the files leave.
        long PhotoShare(List<int> indexes)
        {
            var photos = indexes.Count(i => items[i].IsPhoto);
            var left = room - indexes.Where(i => !items[i].IsPhoto).Sum(i => items[i].Bytes + PartOverheadBytes);
            return photos == 0 ? left : left / photos - PartOverheadBytes;
        }

        // A photo without other items keeps its caption when most of a message is left for it: sending the caption on its own
        // would cost a second message for a few bytes.
        long Floor(long bytes, bool alone) => alone ? Math.Min(bytes, whole * 3 / 4) : bytes;
    }
}
