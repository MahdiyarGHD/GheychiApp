namespace Gheychi.Core.Navigation;

/// <summary>Identifies the newest navigation request across asynchronous work.</summary>
public sealed class LatestNavigationRequest
{
    private long _version;

    public long Begin() => Interlocked.Increment(ref _version);

    public bool IsCurrent(long version) => version == Volatile.Read(ref _version);
}
