using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class OutgoingPlanTests
{
    private const string Text = "سلام";

    private static readonly MmsLimits Limits = new();
    private static readonly MmsLimits Off = new(Enabled: false);

    private static readonly AttachmentItem Photo = new("a", "sea.jpg", "image/jpeg", 4_000_000);
    private static readonly AttachmentItem Contact = new("b", "Sara.vcf", "text/x-vcard", 200);
    private static readonly AttachmentItem Pdf = new("c", "plan.pdf", "application/pdf", 50_000);

    private static OutgoingPlanResult Build(string? text, AttachmentItem[] items, MmsLimits? limits = null, int recipients = 1) =>
        OutgoingPlan.Build(text, items, items.Select(i => i == Photo ? 100 * 1024 : i.Size).ToList(), limits ?? Limits, recipients);

    private static (OutgoingKind, string?, string)[] Shape(OutgoingPlanResult plan) =>
        plan.Messages.Select(m => (m.Kind, m.Text, string.Join(",", m.Items))).ToArray();

    [Fact]
    public void Build_TextToOnePerson_IsOneSms()
    {
        Assert.Equal([(OutgoingKind.Sms, Text, "")], Shape(Build(Text, [], Off)));
    }

    [Fact]
    public void Build_ContactsToOnePerson_AreAnSmsEachAfterTheText()
    {
        var plan = Build(Text, [Contact, Contact], Off);

        Assert.Equal(OutgoingRefusal.None, plan.Refusal);
        Assert.Equal([(OutgoingKind.Sms, Text, ""), (OutgoingKind.Sms, null, "0"), (OutgoingKind.Sms, null, "1")], Shape(plan));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n ")]
    public void Build_WithoutText_NoMessageIsSentForIt(string? text)
    {
        Assert.Equal([(OutgoingKind.Sms, null, "0")], Shape(Build(text, [Contact])));
        Assert.Equal([(OutgoingKind.Mms, null, "0")], Shape(Build(text, [Photo])));
        Assert.Empty(Build(text, []).Messages);
        Assert.Empty(Build(text, [], recipients: 3).Messages);
    }

    [Fact]
    public void Build_ContactWithAPhoto_GoesInTheMms()
    {
        var plan = Build(Text, [Contact, Photo]);

        Assert.Equal([(OutgoingKind.Mms, Text, "0,1")], Shape(plan));
        Assert.InRange(plan.Messages[0].PhotoBudget, 100 * 1024, Limits.MaxMessageBytes);
    }

    [Fact]
    public void Build_SeveralMms_TheTextGoesWithTheFirst()
    {
        Assert.Equal(
            [(OutgoingKind.Mms, Text, "0,1"), (OutgoingKind.Mms, null, "2,3")],
            Shape(Build(Text, [Photo, Photo, Photo, Pdf])));
    }

    [Fact]
    public void Build_ToAGroup_IsAlwaysMms()
    {
        Assert.Equal([(OutgoingKind.Mms, Text, "")], Shape(Build(Text, [], recipients: 2)));
        Assert.Equal([(OutgoingKind.Mms, Text, "0,1")], Shape(Build(Text, [Contact, Contact], recipients: 2)));
    }

    [Fact]
    public void Build_MmsOff_IsRefusedOnlyWhenOneIsNeeded()
    {
        Assert.Equal(OutgoingRefusal.MmsOff, Build(Text, [Photo], Off).Refusal);
        Assert.Equal(OutgoingRefusal.MmsOff, Build(Text, [], Off, recipients: 2).Refusal);
        Assert.Empty(Build(Text, [Photo], Off).Messages);
    }

    [Fact]
    public void Build_MorePeopleThanTheCarrierTakes_IsRefused()
    {
        var limits = new MmsLimits(MaxRecipients: 10);

        Assert.Equal(OutgoingRefusal.None, Build(Text, [Photo], limits, recipients: 10).Refusal);
        Assert.Equal(OutgoingRefusal.TooManyPeople, Build(Text, [Photo], limits, recipients: 11).Refusal);
    }

    [Fact]
    public void Build_ItemThatDoesNotFit_IsNamed()
    {
        var plan = Build(Text, [Photo, Pdf with { Size = 400 * 1024 }]);

        Assert.Equal(OutgoingRefusal.ItemTooBig, plan.Refusal);
        Assert.Equal(1, plan.Item);
        Assert.Empty(plan.Messages);
    }

    // Made smaller it would stop moving, so it goes as it is or not at all.
    [Theory]
    [InlineData("image/gif")]
    [InlineData("image/GIF; name=cat.gif")]
    public void Build_Gif_IsNotShrunk(string contentType)
    {
        var gif = new AttachmentItem("d", "cat.gif", contentType, 100 * 1024);

        Assert.Equal(0, Assert.Single(Build(Text, [gif]).Messages).PhotoBudget);
        Assert.Equal(OutgoingRefusal.ItemTooBig, Build(Text, [gif with { Size = 400 * 1024 }]).Refusal);
    }

    [Fact]
    public void Build_TextThatDoesNotFit_IsRefusedWithoutAnItem()
    {
        // Four letters, eight bytes.
        Assert.Equal(OutgoingRefusal.None, Build(Text, [Photo], new MmsLimits(MaxTextBytes: 8)).Refusal);

        var overTextLimit = Build(Text, [Photo], new MmsLimits(MaxTextBytes: 7));
        Assert.Equal((OutgoingRefusal.ItemTooBig, -1), (overTextLimit.Refusal, overTextLimit.Item));

        var overMessageLimit = Build(new string('a', Limits.MaxMessageBytes), [], recipients: 2);
        Assert.Equal((OutgoingRefusal.ItemTooBig, -1), (overMessageLimit.Refusal, overMessageLimit.Item));
    }

    [Fact]
    public void Build_LargeGroup_LeavesRoomForItsAddresses()
    {
        var one = Build(null, [Photo]).Messages[0].PhotoBudget;
        var hundred = Build(null, [Photo], recipients: 100).Messages[0].PhotoBudget;

        Assert.True(one - hundred >= 99 * "+989120000000/TYPE=PLMN".Length);
    }

    [Fact]
    public void Build_LongNames_StayWithinTheLimitOnceEncoded()
    {
        // The longest name Android allows a file, ten times, with files that fill a message but for what is set aside.
        var size = Limits.MaxMessageBytes / 10 - 400;
        var items = Enumerable.Repeat(Pdf with { Name = new string('س', 125) + ".pdf", Size = size }, 10).ToArray();

        Assert.All(Build(null, items).Messages, m =>
        {
            var parts = m.Items.Select(i => new MmsPart(items[i].ContentType, items[i].Name, "item" + i, new byte[size])).ToList();
            var pdu = MmsPdu.EncodeSend(new MmsSendRequest("T1", ["+989120000000"], null, parts));
            Assert.InRange(pdu.Length, 0, Limits.MaxMessageBytes);
        });
    }
}
