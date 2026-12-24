using Gheychi.Core.Mms;
using Gheychi.Core.Models;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class MessageMergeTests
{
    private const long Second = 1_790_000_000;

    // The two stores as Android keeps them: SMS in milliseconds, MMS in seconds, each with ids of its own.
    private static readonly (long DateMs, long Id)[] SmsStore =
    [
        ((Second - 5) * 1000 + 300, 1),
        (Second * 1000, 2),
        (Second * 1000, 3),
        (Second * 1000 + 500, 4),
        (Second * 1000 + 999, 5),
        ((Second + 1) * 1000, 6),
        ((Second + 1) * 1000 + 1, 57),
        // Stored later than the ones above but older, as after restoring a backup.
        ((Second - 1) * 1000 + 999, 58)
    ];

    private static readonly (long Seconds, long Id)[] MmsStore =
    [
        (Second - 5, 1),
        (Second - 1, 2),
        (Second, 3),
        (Second, 4),
        (Second, 57),
        (Second + 1, 58),
        (Second + 2, 59),
        (Second, 60)
    ];

    private static SmsMessage Message(long id, long dateMs) =>
        new(id, 1, "+989120000000", "text", DateTimeOffset.FromUnixTimeMilliseconds(dateMs).LocalDateTime, false, false, false, 1);

    private static long MillisOf(SmsMessage message) => new DateTimeOffset(message.Timestamp.ToUniversalTime()).ToUnixTimeMilliseconds();

    private static List<SmsMessage> SmsPage(int limit, SmsPageCursor? olderThan) => SmsStore
        .Where(r => olderThan is not { } below || r.DateMs < below.DateMs || (r.DateMs == below.DateMs && r.Id < below.Id))
        .OrderByDescending(r => r.DateMs).ThenByDescending(r => r.Id)
        .Take(limit)
        .Select(r => Message(r.Id, r.DateMs))
        .ToList();

    private static List<SmsMessage> MmsPage(int limit, SmsPageCursor? olderThan)
    {
        MmsCursor? cursor = olderThan is { } older ? MessageMerge.ToStore(older) : null;
        return MmsStore
            .Where(r => cursor is not { } below || r.Seconds < below.BeforeSeconds || (r.Seconds == below.SameSecond && r.Id < below.BelowStoreId))
            .OrderByDescending(r => r.Seconds).ThenByDescending(r => r.Id)
            .Take(limit)
            .Select(r => Message(MmsRowId.FromStore(r.Id), r.Seconds * 1000))
            .ToList();
    }

    private static List<long> TextRowIds() => MessageMerge.NewestFirst(
            SmsPage(int.MaxValue, null).Select(m => new ThreadTextRow(m.Id, MillisOf(m), m.Body)).ToList(),
            MmsPage(int.MaxValue, null).Select(m => new ThreadTextRow(m.Id, MillisOf(m), m.Body)).ToList())
        .Select(r => r.Id)
        .ToList();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void Paging_GivesEveryRowOnce_InTheOrderOfTheTextRows(int pageSize)
    {
        var paged = new List<long>();
        SmsPageCursor? cursor = null;
        while (MessageMerge.NewestFirst(SmsPage(pageSize, cursor), MmsPage(pageSize, cursor), pageSize) is { Count: > 0 } page)
        {
            Assert.True(page.Count <= pageSize);
            Assert.True(paged.Count < SmsStore.Length + MmsStore.Length, "Paging repeats itself.");
            paged.AddRange(page.Select(m => m.Id));
            cursor = new SmsPageCursor(MillisOf(page[^1]), page[^1].Id);
        }

        Assert.Equal(SmsStore.Length + MmsStore.Length, paged.Distinct().Count());
        Assert.Equal(TextRowIds(), paged);
    }

    [Fact]
    public void NewestFirst_SameMillisecond_PutsTheMmsFirst()
    {
        var merged = MessageMerge.NewestFirst([Message(9, 5000), Message(8, 5000)], [Message(MmsRowId.FromStore(1), 5000)], null);

        Assert.Equal([MmsRowId.FromStore(1), 9, 8], merged.Select(m => m.Id));
    }

    [Fact]
    public void NewestFirst_NothingInOneStore_GivesTheOther()
    {
        var sms = SmsPage(10, null);

        Assert.Equal(sms, MessageMerge.NewestFirst(sms, [], null));
        Assert.Equal(sms.Take(2), MessageMerge.NewestFirst([], sms, 2));
    }

    // Local times repeat for an hour when the clocks are set back, so what they read must not decide.
    [Fact]
    public void NewestFirst_ComparesTheRealTime()
    {
        var older = Message(1, Second * 1000);
        var newer = Message(MmsRowId.FromStore(1), Second * 1000 + 60_000);
        newer = newer with { Timestamp = newer.Timestamp.ToUniversalTime() };

        Assert.Equal([newer, older], MessageMerge.NewestFirst([older], [newer], null));
    }

    [Fact]
    public void ToStore_SmsCursor_TakesTheMmsOfThatSecondOnlyWhenTheyAreOlder()
    {
        // At .000 the MMS of the same second came before the SMS, so they were on the page already.
        Assert.Equal(new MmsCursor(Second, Second, 0), MessageMerge.ToStore(new SmsPageCursor(Second * 1000, 40)));
        Assert.Equal(new MmsCursor(Second + 1, Second, 0), MessageMerge.ToStore(new SmsPageCursor(Second * 1000 + 1, 40)));
        Assert.Equal(new MmsCursor(Second + 1, Second, 0), MessageMerge.ToStore(new SmsPageCursor(Second * 1000 + 999, 40)));
    }

    [Fact]
    public void ToStore_MmsCursor_GoesOnBelowItsRow()
    {
        Assert.Equal(new MmsCursor(Second, Second, 57), MessageMerge.ToStore(new SmsPageCursor(Second * 1000, MmsRowId.FromStore(57))));
    }
}
