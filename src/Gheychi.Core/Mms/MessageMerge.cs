using Gheychi.Core.Models;

namespace Gheychi.Core.Mms;

/// <summary>
/// The rows of the MMS store older than a cursor: <c>date &lt; BeforeSeconds</c>, or <c>date = SameSecond</c> and
/// <c>_id &lt; BelowStoreId</c>.
/// </summary>
public readonly record struct MmsCursor(long BeforeSeconds, long SameSecond, long BelowStoreId);

/// <summary>
/// Makes one conversation of Android's two message stores. The order is newest first by time, then by the app's id, which
/// puts an MMS (see <see cref="MmsRowId"/>) before the SMS of the same millisecond. Pages, their cursors and the text rows
/// all have to use this order, or paging repeats some messages and skips others.
/// </summary>
public static class MessageMerge
{
    /// <summary>Both inputs are newest first; the result has at most <paramref name="limit"/> rows.</summary>
    public static List<SmsMessage> NewestFirst(IReadOnlyList<SmsMessage> sms, IReadOnlyList<SmsMessage> mms, int? limit) =>
        // Local times repeat when the clocks are set back; the stores order by the real time.
        Merge(sms, mms, limit ?? int.MaxValue, m => (m.Timestamp.ToUniversalTime().Ticks, m.Id));

    /// <summary>Both inputs are newest first.</summary>
    public static List<ThreadTextRow> NewestFirst(IReadOnlyList<ThreadTextRow> sms, IReadOnlyList<ThreadTextRow> mms) =>
        Merge(sms, mms, int.MaxValue, r => (r.DateMs, r.Id));

    /// <summary>Where the MMS store goes on below a cursor. It counts seconds, so its rows are at .000 of theirs.</summary>
    public static MmsCursor ToStore(SmsPageCursor cursor)
    {
        var second = cursor.DateMs / 1000;
        return new MmsCursor(
            // Past .000 the MMS of the cursor's own second are older than it.
            cursor.DateMs % 1000 > 0 ? second + 1 : second,
            second,
            MmsRowId.IsMms(cursor.Id) ? MmsRowId.ToStore(cursor.Id) : 0);
    }

    private static List<T> Merge<T>(IReadOnlyList<T> sms, IReadOnlyList<T> mms, int limit, Func<T, (long Time, long Id)> keyOf)
    {
        var count = Math.Min(limit, sms.Count + mms.Count);
        var merged = new List<T>(count);
        int s = 0, m = 0;
        while (merged.Count < count)
        {
            var takeMms = s == sms.Count || (m < mms.Count && keyOf(mms[m]).CompareTo(keyOf(sms[s])) > 0);
            merged.Add(takeMms ? mms[m++] : sms[s++]);
        }

        return merged;
    }
}
