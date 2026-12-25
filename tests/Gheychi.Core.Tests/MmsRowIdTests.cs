using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class MmsRowIdTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(57)]
    [InlineData(int.MaxValue)]
    public void FromStore_GivesAPositiveIdThatLeadsBackToTheRow(long storeId)
    {
        var id = MmsRowId.FromStore(storeId);

        Assert.True(id > 0);
        Assert.True(MmsRowId.IsMms(id));
        Assert.Equal(storeId, MmsRowId.ToStore(id));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(57)]
    [InlineData(int.MaxValue)]
    public void IsMms_SmsIds_AreNot(long id) => Assert.False(MmsRowId.IsMms(id));

    [Fact]
    public void FromStore_KeepsTheOrderOfTheStoreAboveEverySms()
    {
        Assert.True(MmsRowId.FromStore(1) > int.MaxValue);
        Assert.True(MmsRowId.FromStore(2) > MmsRowId.FromStore(1));
    }
}
