namespace Gheychi.Core.Services;

/// <summary>A message the user sent to a saved contact. <see cref="Key"/> is the contact's lookup key.</summary>
public readonly record struct SentSms(string Key, long ThreadId, string Address, string Name, long DateMs);

public sealed record FrequentContact(string Key, long ThreadId, string Address, string Name);

/// <summary>The people the user writes to most, newest sends weighing most (Search's frequent-contacts row).</summary>
public static class FrequentContacts
{
    public const int MaxCount = 8;
    public const long WindowMs = 90L * 24 * 60 * 60 * 1000;
    private const double HalfLifeDays = 30;
    private const double DayMs = 24d * 60 * 60 * 1000;

    /// <param name="removedAt">Contacts the user took off the row: only sends after that moment count.</param>
    public static IReadOnlyList<FrequentContact> Rank(
        IEnumerable<SentSms> sent, IReadOnlyDictionary<string, long> removedAt, long nowMs, int max = MaxCount)
    {
        var scores = new Dictionary<string, (double Score, SentSms Newest)>();
        foreach (var sms in sent)
        {
            if (nowMs - sms.DateMs > WindowMs || (removedAt.TryGetValue(sms.Key, out var removed) && sms.DateMs <= removed))
                continue;

            var weight = Math.Pow(0.5, Math.Max(0, nowMs - sms.DateMs) / DayMs / HalfLifeDays);
            scores[sms.Key] = scores.TryGetValue(sms.Key, out var s)
                ? (s.Score + weight, sms.DateMs > s.Newest.DateMs ? sms : s.Newest)
                : (weight, sms);
        }

        return scores.Values
            .OrderByDescending(s => s.Score)
            .ThenByDescending(s => s.Newest.DateMs)
            .Take(max)
            .Select(s => new FrequentContact(s.Newest.Key, s.Newest.ThreadId, s.Newest.Address, s.Newest.Name))
            .ToList();
    }
}
