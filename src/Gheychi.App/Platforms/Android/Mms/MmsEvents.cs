using Gheychi.Core.Mms;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>Tells the open screens about stored multimedia messages that changed under them.</summary>
internal static class MmsEvents
{
    /// <summary>
    /// Raised on the main thread with the conversation and the message's id (<see cref="MmsRowId"/>) before and after. The same
    /// id twice: its download started or failed. The second is 0 when it is gone from this conversation, the first when it is new in it.
    /// </summary>
    public static event Action<long, long, long>? RowChanged;

    /// <param name="oldStoreId">The store's own ids, 0 for none.</param>
    public static void RaiseRowChanged(long threadId, long oldStoreId, long newStoreId) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                RowChanged?.Invoke(threadId, Exposed(oldStoreId), Exposed(newStoreId));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"RowChanged handler failed: {ex}");
            }
        });

    private static long Exposed(long storeId) => storeId > 0 ? MmsRowId.FromStore(storeId) : 0;
}
