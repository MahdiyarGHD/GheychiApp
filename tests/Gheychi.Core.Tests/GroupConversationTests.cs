using System.Globalization;
using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class GroupConversationTests
{
    private const string Sara = "+989120000001";
    private const string Reza = "+989120000002";
    private const string Mina = "+989120000003";
    private const string Group = Sara + ";" + Reza + ";" + Mina;

    private static string? NameOf(string number) => number switch { Sara => "Sara", Mina => "Mina", _ => null };

    [Theory]
    [InlineData(Group, true)]
    [InlineData("a@b.ir;" + Sara, true)]
    [InlineData(Sara, false)]
    [InlineData(Sara + ";", false)]
    [InlineData("Shop;Sale", false)]
    [InlineData(Sara + ";Unknown", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsGroup_IsSeveralPeopleWhoCanBeWrittenTo(string? address, bool expected) => Assert.Equal(expected, GroupConversation.IsGroup(address));

    [Fact]
    public void AddressOf_LeavesOutTheOwnNumberAndDoubles()
    {
        Assert.Equal(Group, GroupConversation.AddressOf([Sara, "+989350000009", Reza, "09120000002", Mina], ["09350000009"]));
    }

    [Fact]
    public void AddressOf_IsOnePersonWhenNobodyElseIsLeft()
    {
        Assert.Equal(Sara, GroupConversation.AddressOf([Sara, Reza], [Reza]));
        // A conversation with oneself.
        Assert.Equal(Sara, GroupConversation.AddressOf([Sara], [Sara]));
        Assert.Equal(Sara, GroupConversation.AddressOf([Sara, "09120000001"], [Sara]));
    }

    [Theory]
    [InlineData("en-US", "Sara, Mina, \u2066+98\u00A0912\u00A0000\u00A00002\u2069")]
    [InlineData("fa-IR", "Sara\u060C Mina\u060C \u2066+98\u00A0912\u00A0000\u00A00002\u2069")]
    public void Title_HasTheNamesThenTheNumbers(string culture, string expected)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            Assert.Equal(expected, GroupConversation.Title(Group, NameOf));
            Assert.Equal(expected, GroupConversation.KnownTitle(Group, NameOf));
            Assert.Null(GroupConversation.KnownTitle(Group, _ => null));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [Theory]
    [InlineData(null, Sara, true)]
    [InlineData(Reza, Sara, true)]
    [InlineData(Sara, Sara, false)]
    [InlineData("09120000001", Sara, false)]
    [InlineData("+19120000001", Sara, true)]
    [InlineData(Sara, null, false)]
    [InlineData(null, "", false)]
    public void StartsRun_WhenTheMessageBeforeIsNotTheirs(string? before, string? sender, bool expected) =>
        Assert.Equal(expected, GroupConversation.StartsRun(before, sender));

    [Fact]
    public void HasSamePeople_WhateverTheirOrderAndForm()
    {
        Assert.True(GroupConversation.HasSamePeople([Sara, Reza], [Reza, "09120000001"]));
        Assert.False(GroupConversation.HasSamePeople([Sara, Reza], [Sara]));
        Assert.False(GroupConversation.HasSamePeople([Sara], [Sara, Reza]));
        Assert.False(GroupConversation.HasSamePeople([Sara, Reza], [Reza, "+19120000001"]));
    }

    [Fact]
    public void NothingForOnePerson_TakesAMemberOfAGroup()
    {
        var key = PhoneNumberNormalizer.ToLookupKey(Group);

        Assert.Equal(key, PhoneNumberNormalizer.ToLookupKey($"{Mina};09120000001;{Reza}"));
        Assert.DoesNotContain(key, GroupConversation.People(Group).Select(PhoneNumberNormalizer.ToLookupKey));
        Assert.Null(PhoneNumberNormalizer.ToContactKey(Group));
        Assert.False(PhoneNumberNormalizer.IsAlphanumeric("a@b.ir;" + Sara));
        Assert.Equal(Group, PhoneNumberNormalizer.ToSendAddress("+98 912 000 0001; +98 912 000 0002;+98 912 000 0003"));
        Assert.Equal(new ThreadProfileActions(Call: false, Text: true, Details: false, Search: true), ThreadProfileActions.For(Group));
        Assert.False(ThreadProfileActions.CanReply(Sara + ";Unknown"));
    }
}
