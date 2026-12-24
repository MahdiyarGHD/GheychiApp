using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class SearchSectionsTests
{
    private sealed record Hit(int Id, bool Name, bool Message);

    private static (IReadOnlyList<Hit> Shown, int Total, IReadOnlyList<Hit> Messages) Split(bool showAll, params Hit[] hits) =>
        SearchSections.Split(hits, h => h.Name, h => h.Message, showAll);

    [Fact]
    public void AChatFoundBothWaysIsInBothSections()
    {
        var both = new Hit(1, true, true);
        var (shown, total, messages) = Split(false, both, new Hit(2, false, true), new Hit(3, true, false));

        Assert.Equal([1, 3], shown.Select(h => h.Id));
        Assert.Equal(2, total);
        Assert.Equal([1, 2], messages.Select(h => h.Id));
    }

    [Theory]
    [InlineData(5, false, 5)]
    [InlineData(6, false, 5)]
    [InlineData(6, true, 6)]
    public void ChatsAreCappedUntilAllAreAskedFor(int count, bool showAll, int expected)
    {
        var (shown, total, _) = Split(showAll, Enumerable.Range(1, count).Select(i => new Hit(i, true, false)).ToArray());

        Assert.Equal(expected, shown.Count);
        Assert.Equal(count, total);
    }

    [Theory]
    [InlineData('\u06CC', '\u0631', true)]
    [InlineData('\u062F', '\u0639', false)]
    [InlineData('\u06CC', ' ', false)]
    [InlineData('a', 'b', false)]
    public void Only_letters_written_joined_need_a_joiner_at_the_cut(char left, char right, bool expected) =>
        Assert.Equal(expected, SearchTextHelper.LettersConnect(left, right));
}
