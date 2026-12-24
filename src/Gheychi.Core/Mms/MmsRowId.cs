namespace Gheychi.Core.Mms;

/// <summary>
/// The id a multimedia message has in the app. Android numbers its SMS and MMS rows separately, so both stores have a
/// message 57: stars, reactions and paging would take one for the other. A bit no SMS id reaches marks the MMS ones; the
/// id stays positive, which the rest of the app reads as "stored", and every SMS id keeps its meaning.
/// </summary>
public static class MmsRowId
{
    private const long Mark = 1L << 40;

    public static bool IsMms(long id) => id > Mark;

    /// <summary>The app's id of row <paramref name="storeId"/> of <c>content://mms</c>.</summary>
    public static long FromStore(long storeId) => Mark | storeId;

    /// <summary>The row in <c>content://mms</c> of an id for which <see cref="IsMms"/> holds.</summary>
    public static long ToStore(long id) => id & ~Mark;
}
