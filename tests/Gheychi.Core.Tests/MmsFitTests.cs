using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class MmsFitTests
{
    private const int Limit = 300 * 1024;
    private const int Room = Limit - MmsFit.MessageOverheadBytes;
    private const int Part = MmsFit.PartOverheadBytes;

    private static MmsFitItem Photo(int kilobytes) => new(kilobytes * 1024L, true);

    private static MmsFitItem File(int kilobytes) => new(kilobytes * 1024L, false);

    private static int[][] ItemsOf(MmsFitResult result) => result.Messages.Select(m => m.Items.ToArray()).ToArray();

    [Fact]
    public void Plan_OnePhoto_GetsTheWholeRoom()
    {
        var message = Assert.Single(MmsFit.Plan([Photo(80)], 0, Limit).Messages);

        Assert.Equal([0], message.Items);
        Assert.Equal(Room - Part, message.PhotoBudget);
    }

    [Fact]
    public void Plan_FilesTakeTheirsFirst()
    {
        var message = Assert.Single(MmsFit.Plan([Photo(80), File(100)], 0, Limit).Messages);

        Assert.Equal([0, 1], message.Items);
        Assert.Equal(Room - 100 * 1024 - 2 * Part, message.PhotoBudget);
    }

    [Fact]
    public void Plan_TwoPhotos_ShareEvenly()
    {
        var message = Assert.Single(MmsFit.Plan([Photo(80), Photo(20)], 0, Limit).Messages);

        Assert.Equal(Room / 2 - Part, message.PhotoBudget);
    }

    [Fact]
    public void Plan_FourPhotosTooManyForOne_AreSplitInOrder()
    {
        var result = MmsFit.Plan([Photo(100), Photo(100), Photo(100), Photo(100)], 0, Limit);

        Assert.Equal([[0, 1], [2, 3]], ItemsOf(result));
        Assert.All(result.Messages, m => Assert.Equal(Room / 2 - Part, m.PhotoBudget));
    }

    // Their floors add up to less than the room, but the even share is below what the first one needs.
    [Fact]
    public void Plan_EvenShareBelowOnePhotosFloor_IsSplit()
    {
        Assert.Equal([[0], [1]], ItemsOf(MmsFit.Plan([Photo(200), Photo(50)], 0, Limit)));
    }

    [Fact]
    public void Plan_FileBetweenPhotos_KeepsItsPlace()
    {
        Assert.Equal([[0, 1, 2]], ItemsOf(MmsFit.Plan([Photo(50), File(20), Photo(50)], 0, Limit)));
        Assert.Equal([[0, 1], [2]], ItemsOf(MmsFit.Plan([Photo(100), File(150), Photo(100)], 0, Limit)));
    }

    [Fact]
    public void Plan_FilesOnly_HaveNoPhotoBudget()
    {
        var result = MmsFit.Plan([File(200), File(50), File(200)], 0, Limit);

        Assert.Equal([[0, 1], [2]], ItemsOf(result));
        Assert.All(result.Messages, m => Assert.Equal(0, m.PhotoBudget));
    }

    [Fact]
    public void Plan_ItemThatCannotFitAlone_IsNamed()
    {
        var result = MmsFit.Plan([Photo(50), File(10), new MmsFitItem(Room - Part + 1, false)], 0, Limit);

        Assert.Equal(2, result.TooBigItem);
        Assert.Empty(result.Messages);
        Assert.Equal(-1, MmsFit.Plan([new MmsFitItem(Room - Part, false)], 0, Limit).TooBigItem);
    }

    [Fact]
    public void Plan_PhotoIsNeverTooBig()
    {
        var result = MmsFit.Plan([Photo(5000), Photo(5000)], 0, Limit);

        Assert.Equal(-1, result.TooBigItem);
        Assert.Equal([[0], [1]], ItemsOf(result));
        Assert.All(result.Messages, m => Assert.Equal(Room - Part, m.PhotoBudget));
    }

    // 98 KB fit without the caption, 150 KB do not even then: neither is worth a second message for the caption.
    [Theory]
    [InlineData(50)]
    [InlineData(98)]
    [InlineData(150)]
    public void Plan_PhotoAlone_KeepsItsCaption(int kilobytes)
    {
        Assert.Equal([[0]], ItemsOf(MmsFit.Plan([Photo(kilobytes)], 3000, 100 * 1024)));
    }

    [Fact]
    public void Plan_TextCountsOnlyForTheFirstMessage()
    {
        var result = MmsFit.Plan([Photo(100), Photo(100), Photo(100), Photo(100)], 1000, Limit);

        Assert.Equal([[0, 1], [2, 3]], ItemsOf(result));
        Assert.Equal((Room - 1000) / 2 - Part, result.Messages[0].PhotoBudget);
        Assert.Equal(Room / 2 - Part, result.Messages[1].PhotoBudget);
    }

    [Fact]
    public void Plan_ItemThatFitsOnlyWithoutTheText_GoesAfterIt()
    {
        Assert.Equal([[], [0]], ItemsOf(MmsFit.Plan([new MmsFitItem(Room - Part, false)], 10, Limit)));
    }

    [Fact]
    public void Plan_NoItems_IsOneMessageOnlyWhenThereIsText()
    {
        Assert.Equal([[]], ItemsOf(MmsFit.Plan([], 10, Limit)));
        Assert.Empty(MmsFit.Plan([], 0, Limit).Messages);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(300)]
    [InlineData(1024)]
    [InlineData(5 * 1024)]
    public void Plan_AnyItems_AllGoOutInOrderWithinTheLimit(int kilobytes)
    {
        var random = new Random(1);
        var limit = kilobytes * 1024;
        var fileRoom = limit - MmsFit.MessageOverheadBytes - Part;

        for (var round = 0; round < 2000; round++)
        {
            // Lists of small items as well as of large ones; some photos are too big even alone.
            var scale = random.NextDouble();
            var items = Enumerable.Range(0, random.Next(1, MmsFit.MaxItems + 1))
                .Select(_ => random.Next(2) == 0
                    ? new MmsFitItem((long)(random.NextDouble() * scale * limit * 1.3), true)
                    : new MmsFitItem((long)(random.NextDouble() * scale * fileRoom), false))
                .ToList();
            var text = random.Next(2) == 0 ? random.Next(500) : random.Next(fileRoom);

            var result = MmsFit.Plan(items, text, limit);

            Assert.Equal(-1, result.TooBigItem);
            Assert.Equal(Enumerable.Range(0, items.Count), result.Messages.SelectMany(m => m.Items));
            for (var i = 0; i < result.Messages.Count; i++)
            {
                var message = result.Messages[i];
                var bytes = message.Items.Sum(item => Part + (items[item].IsPhoto ? message.PhotoBudget : items[item].Bytes));
                Assert.InRange(MmsFit.MessageOverheadBytes + (i == 0 ? text : 0) + bytes, 0, limit);

                var floor = message.Items.Max(item => items[item].IsPhoto ? items[item].Bytes : (long?)null) ?? 0;
                Assert.True(message.PhotoBudget >= (message.Items.Count == 1 ? Math.Min(floor, limit * 2 / 3) : floor));
            }
        }
    }
}
