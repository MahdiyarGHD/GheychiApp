using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class FrequentContactsTests
{
    private const long Day = 24L * 60 * 60 * 1000;
    private const long Now = 1_000 * Day;

    private static SentSms Sent(string key, long daysAgo, long thread = 0) =>
        new(key, thread == 0 ? key.GetHashCode() : thread, "+98" + key, key, Now - daysAgo * Day);

    private static readonly Dictionary<string, long> NoneRemoved = [];

    [Fact]
    public void RecentMessagesOutweighOldOnes()
    {
        // Two sends 60 days ago score 0.25 + 0.25; one today scores 1.
        var ranked = FrequentContacts.Rank([Sent("a", 60), Sent("a", 60), Sent("b", 0)], NoneRemoved, Now);
        Assert.Equal(["b", "a"], ranked.Select(c => c.Key));
    }

    [Fact]
    public void MessagesOutsideTheWindowDoNotCount()
    {
        Assert.Empty(FrequentContacts.Rank([Sent("a", 91)], NoneRemoved, Now));
    }

    [Fact]
    public void KeepsAtMostMax()
    {
        var sent = Enumerable.Range(0, 12).Select(i => Sent("k" + i, i));
        Assert.Equal(8, FrequentContacts.Rank(sent, NoneRemoved, Now).Count);
    }

    [Fact]
    public void RemovedContactCountsOnlyLaterSends()
    {
        var removed = new Dictionary<string, long> { ["a"] = Now - 5 * Day };
        Assert.Empty(FrequentContacts.Rank([Sent("a", 10)], removed, Now));
        Assert.Single(FrequentContacts.Rank([Sent("a", 10), Sent("a", 1)], removed, Now));
    }

    [Fact]
    public void UsesTheNewestThreadOfAContact()
    {
        var ranked = FrequentContacts.Rank([Sent("a", 5, thread: 1), Sent("a", 1, thread: 2)], NoneRemoved, Now);
        Assert.Equal(2, ranked.Single().ThreadId);
    }

    [Fact]
    public void TieGoesToTheNewestSend()
    {
        var ranked = FrequentContacts.Rank([Sent("a", 0), Sent("b", 0) with { DateMs = Now - 1 }], NoneRemoved, Now);
        Assert.Equal("a", ranked[0].Key);
    }
}
