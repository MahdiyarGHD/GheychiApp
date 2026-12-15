using Gheychi.App.Theming;
using Xunit;

namespace Gheychi.Core.Tests;

public class InboxSectionsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Single_conversation_is_a_complete_card_without_a_gap(bool pinned)
    {
        Assert.Equal(new InboxSections(true, true, false), InboxSections.At([pinned], 0));
    }

    [Fact]
    public void Pinned_and_regular_conversations_form_two_cards()
    {
        bool[] pinned = [true, true, false, false];
        Assert.Equal(new InboxSections(true, false, false), InboxSections.At(pinned, 0));
        Assert.Equal(new InboxSections(false, true, true), InboxSections.At(pinned, 1));
        Assert.Equal(new InboxSections(true, false, false), InboxSections.At(pinned, 2));
        Assert.Equal(new InboxSections(false, true, false), InboxSections.At(pinned, 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Uniform_list_has_no_section_gap(bool value)
    {
        bool[] pinned = [value, value, value];
        Assert.True(InboxSections.At(pinned, 0).First);
        Assert.False(InboxSections.At(pinned, 1).First);
        Assert.False(InboxSections.At(pinned, 1).Last);
        Assert.True(InboxSections.At(pinned, 2).Last);
        Assert.All(Enumerable.Range(0, 3), i => Assert.False(InboxSections.At(pinned, i).Gap));
    }

    [Theory]
    [InlineData(207, 1)]
    [InlineData(208, 2)]
    [InlineData(223, 2)]
    [InlineData(224, 2)]
    [InlineData(327, 2)]
    [InlineData(328, 3)]
    public void Preloader_accounts_for_the_gap_after_pinned_rows(double offset, int index)
    {
        Assert.Equal(index, InboxSections.IndexAt(offset, 104, 2, 6, true));
    }

    [Theory]
    [InlineData(0, 6, true)]
    [InlineData(6, 6, true)]
    [InlineData(2, 6, false)]
    public void Ungrouped_or_uniform_lists_use_the_original_geometry(int pinned, int total, bool grouped)
    {
        Assert.Equal(3, InboxSections.IndexAt(312, 104, pinned, total, grouped));
    }
}
