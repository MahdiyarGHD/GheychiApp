using Gheychi.Core.Services;

namespace Gheychi.App.Services;

/// <summary>Contacts taken off Search's frequent row, by lookup key, with when: later sends bring them back.</summary>
public static class FrequentContactRemovals
{
    private const string Key = "frequent_removed_v1";

    public static IReadOnlyDictionary<string, long> GetAll()
    {
        var map = new Dictionary<string, long>();
        foreach (var line in Preferences.Default.Get(Key, string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Split('=') is [var key, var millis] && long.TryParse(millis, out var value))
                map[key] = value;
        }

        return map;
    }

    public static void Remove(string address)
    {
        var key = PhoneNumberNormalizer.ToLookupKey(address);
        if (key.Length == 0)
            return;

        var map = new Dictionary<string, long>(GetAll()) { [key] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        Preferences.Default.Set(Key, string.Join('\n', map.Select(p => $"{p.Key}={p.Value}")));
    }
}
