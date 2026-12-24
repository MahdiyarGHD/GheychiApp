using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Gheychi.Core.Mms;
using Gheychi.Core.Models;
using Gheychi.Core.Scheduling;
using Xunit;

namespace Gheychi.Core.Tests;

public class MmsSendingTests
{
    private const string Job = "0123456789abcdef0123456789abcdef";

    // M-Send.conf with a transaction id, version 1.2, a status and, when accepted, the carrier's id for the message.
    private static byte[] Answer(byte status) =>
        [0x8C, 0x81, 0x98, .. "T1"u8, 0, 0x8D, 0x92, 0x92, status, 0x8B, .. "abc@mmsc"u8, 0];

    [Fact]
    public void Of_Accepted_IsSentWithTheCarriersId() =>
        Assert.Equal(new MmsSendResult(MmsSendState.Sent, 0, "abc@mmsc"), MmsSendResult.Of(-1, 200, Answer(128)));

    [Theory]
    [InlineData(192)]
    [InlineData(228)]
    public void Of_RefusedByTheCarrier_IsFailed(byte status) =>
        Assert.Equal(new MmsSendResult(MmsSendState.Failed, status), MmsSendResult.Of(-1, 0, Answer(status)));

    [Fact]
    public void Of_OkWithoutAReadableAnswer_IsUnconfirmed()
    {
        Assert.Equal(MmsSendState.Unconfirmed, MmsSendResult.Of(-1, 0, null).State);
        Assert.Equal(MmsSendState.Unconfirmed, MmsSendResult.Of(-1, 0, []).State);
        Assert.Equal(MmsSendState.Unconfirmed, MmsSendResult.Of(-1, 0, "<html>"u8.ToArray()).State);
        Assert.Equal(MmsSendState.Unconfirmed, MmsSendResult.Of(-1, 0, Answer(128)[..8]).State);
    }

    [Theory]
    [InlineData(4, 0, MmsSendState.Unconfirmed, 4)]
    [InlineData(4, 404, MmsSendState.Failed, 404)]
    [InlineData(4, 500, MmsSendState.Failed, 500)]
    [InlineData(4, 408, MmsSendState.Unconfirmed, 408)]
    [InlineData(4, 502, MmsSendState.Unconfirmed, 502)]
    [InlineData(4, 504, MmsSendState.Unconfirmed, 504)]
    [InlineData(0, 0, MmsSendState.Unconfirmed, 4)]
    [InlineData(1, 0, MmsSendState.Failed, 1)]
    [InlineData(2, 0, MmsSendState.Failed, 2)]
    [InlineData(3, 0, MmsSendState.Failed, 3)]
    [InlineData(5, 0, MmsSendState.Failed, 5)]
    [InlineData(8, 0, MmsSendState.Failed, 8)]
    [InlineData(32, 0, MmsSendState.Failed, 32)]
    public void Of_AndroidsCodes(int code, int http, MmsSendState state, int failure) =>
        Assert.Equal(new MmsSendResult(state, failure), MmsSendResult.Of(code, http, null));

    [Fact]
    public void TransactionId_EachAttempt_KeepsTheMessage()
    {
        var first = MmsTransactionId.First(Job, 11);
        var second = MmsTransactionId.Next(first);

        Assert.Equal("T0123456789abcdef0b.1", first);
        Assert.Equal("T0123456789abcdef0b.2", second);
        Assert.Equal("T0123456789abcdef0b.10", MmsTransactionId.Next("T0123456789abcdef0b.9"));
        Assert.StartsWith(MmsTransactionId.Prefix(Job), second);
        Assert.Equal(MmsTransactionId.MessageOf(first), MmsTransactionId.MessageOf(second));
        Assert.NotEqual(MmsTransactionId.MessageOf(first), MmsTransactionId.MessageOf(MmsTransactionId.First(Job, 1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("T18f3")]
    [InlineData("T18f3.1")]
    [InlineData("T0123456789abcdef0b.x")]
    public void TransactionId_OfAnotherApp_IsReplaced(string? id)
    {
        var next = MmsTransactionId.Next(id);

        Assert.Matches("^T[0-9a-f]{18}\\.1$", next);
        Assert.NotEqual(next, MmsTransactionId.Next(id));
    }

    [Fact]
    public void Arrange_LayoutNamesEveryPart()
    {
        var parts = MmsLayout.Arrange("a < b", [
            new MmsPart("image/jpeg", "a\"<b>.jpg", null, [1]),
            new MmsPart("text/x-vcard", "c.vcf", null, [2]),
            new MmsPart("text/plain", "notes.txt", null, [3]),
            new MmsPart("audio/amr", "d.amr", null, [4])]);

        Assert.True(parts[0].IsSmil);
        Assert.Equal("a < b", Encoding.UTF8.GetString(parts[1].Data));
        Assert.Equal(1, parts.Count(p => p.IsText));
        Assert.Equal("application/octet-stream", parts[4].ContentType);
        Assert.Equal("notes.txt", parts[4].Name);

        var layout = XDocument.Parse(Encoding.UTF8.GetString(parts[0].Data));
        var named = layout.Descendants().Attributes("src").Select(a => a.Value).ToList();
        Assert.Equal(["cid:item1", "cid:text", "cid:item2", "cid:item3", "cid:item4"], named);
        Assert.Equal(named.Order(), parts.Skip(1).Select(p => "cid:" + p.ContentId).Order());
        Assert.Equal(4, layout.Descendants("par").Count());
    }

    [Fact]
    public void Arrange_TextAlone_HasOnePage()
    {
        var parts = MmsLayout.Arrange("hello", []);

        Assert.Equal(2, parts.Count);
        Assert.Single(XDocument.Parse(Encoding.UTF8.GetString(parts[0].Data)).Descendants("par"));
    }

    [Fact]
    public void Arrange_Layout_FitsInWhatTheFitSetsAside()
    {
        var items = Enumerable.Range(0, MmsFit.MaxItems).Select(_ => new MmsPart("image/jpeg", null, null, new byte[1000])).ToList();
        var pdu = MmsPdu.EncodeSend(new MmsSendRequest(MmsTransactionId.First(Job, 0), ["+989120000000"], null, MmsLayout.Arrange("text", items)));

        Assert.InRange(pdu.Length, 0, 4 + MmsFit.MessageOverheadBytes + items.Count * (1000 + MmsFit.PartOverheadBytes));
    }

    [Fact]
    public void Arrange_OneItem_FitsInWhatTheFitSetsAside()
    {
        var pdu = MmsPdu.EncodeSend(new MmsSendRequest(MmsTransactionId.First(Job, 0), ["+989120000000"], null,
            MmsLayout.Arrange("text", [new MmsPart("image/jpeg", null, null, new byte[1000])])));

        Assert.InRange(pdu.Length, 0, 4 + MmsFit.MessageOverheadBytes + 1000 + MmsFit.PartOverheadBytes);
    }

    [Theory]
    [InlineData(100 * 1024)]
    [InlineData(300 * 1024)]
    [InlineData(1024 * 1024)]
    public void Plan_AsItTravels_StaysWithinTheCarriersLimit(int limit)
    {
        var limits = new MmsLimits(MaxMessageBytes: limit);
        var random = new Random(limit);
        for (var round = 0; round < 100; round++)
        {
            // Long names in Persian take the most bytes for headers.
            var name = new string('\u0639', random.Next(1, 60));
            var people = Enumerable.Range(0, random.Next(1, 10)).Select(i => $"+98912000000{i}").ToList();
            var items = Enumerable.Range(0, random.Next(1, MmsFit.MaxItems + 1))
                .Select(_ => random.Next(3) > 0
                    ? new AttachmentItem("f", name + ".jpg", "image/jpeg", 5_000_000)
                    : new AttachmentItem("f", name + ".pdf", "application/pdf", random.Next(1, limit / 2)))
                .ToList();
            var sizes = items.ConvertAll(i => OutgoingPlan.CanShrink(i) ? random.Next(20_000, 90_000) : i.Size);
            var plan = OutgoingPlan.Build(new string('\u0633', random.Next(1, 2000)), items, sizes, limits, people.Count);

            Assert.Equal(OutgoingRefusal.None, plan.Refusal);
            Assert.Equal(Enumerable.Range(0, items.Count), plan.Messages.SelectMany(m => m.Items));
            foreach (var message in plan.Messages)
            {
                var parts = message.Items.Select(i => new MmsPart(
                    items[i].ContentType, items[i].Name, null, new byte[OutgoingPlan.CanShrink(items[i]) ? message.PhotoBudget : items[i].Size])).ToList();
                var pdu = MmsPdu.EncodeSend(new MmsSendRequest(MmsTransactionId.First(Job, 0), people, null, MmsLayout.Arrange(message.Text, parts)));
                Assert.InRange(pdu.Length, 1, limit);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1500)]
    [InlineData(int.MaxValue)]
    public void Plan_WithACarriersNonsense_RefusesOrFits(int limit)
    {
        var plan = OutgoingPlan.Build("text", [new AttachmentItem("f", "a.pdf", "application/pdf", 5000)], [5000], new MmsLimits(MaxMessageBytes: limit), 2);

        Assert.Equal(limit == int.MaxValue ? OutgoingRefusal.None : OutgoingRefusal.ItemTooBig, plan.Refusal);
    }

    [Fact]
    public void Records_WithoutAttachments_AreSavedAsBefore()
    {
        Assert.Equal(
            """{"ThreadId":1,"Address":"0912","Name":"A","SubId":2,"Text":"t","DateMs":3}""",
            JsonSerializer.Serialize(new MessageDraft(1, "0912", "A", 2, "t", 3)));
        Assert.Equal(
            """{"Id":"i","ThreadId":1,"Address":"0912","Text":"t","SubId":2,"SendAtMillis":3,"IsDelay":true}""",
            JsonSerializer.Serialize(new ScheduledMessage("i", 1, "0912", "t", 2, 3, true)));
    }

    [Fact]
    public void Records_WithAttachments_ComeBackWhole()
    {
        var job = new MmsSendJob(new ScheduledMessage("i", 1, "0912;0913", "t", 2, 3, true, "f"), IsTakenBack: true, IsStored: true);

        Assert.Equal(job, JsonSerializer.Deserialize<MmsSendJob>(JsonSerializer.Serialize(job)));
        Assert.Null(JsonSerializer.Deserialize<MessageDraft>("""{"ThreadId":1,"Address":"0912","Name":"A","SubId":2,"Text":"t","DateMs":3}""")!.Attachments);
    }

    // What an app from before the time was kept knows of a draft.
    private sealed record OldDraft(long ThreadId, string Address, string Name, int SubId, string Text, long DateMs, string? Attachments = null);

    [Fact]
    public void Draft_WithATime_ComesBackWhole_AndIsReadByAnOlderApp()
    {
        var draft = new MessageDraft(1, "0912", "A", 2, "t", 3, "f", 4);
        var json = JsonSerializer.Serialize(draft);

        Assert.Equal(draft, JsonSerializer.Deserialize<MessageDraft>(json));
        Assert.Equal(new OldDraft(1, "0912", "A", 2, "t", 3, "f"), JsonSerializer.Deserialize<OldDraft>(json));
        Assert.DoesNotContain("SendAtMillis", JsonSerializer.Serialize(draft with { SendAtMillis = null }));
    }

    [Theory]
    [InlineData("0912", null, false)]
    [InlineData("0912", "f", true)]
    [InlineData("0912;0913", null, true)]
    public void ScheduledMessage_IsMultimedia(string address, string? attachments, bool expected) =>
        Assert.Equal(expected, new ScheduledMessage("i", 1, address, "t", 2, 3, true, attachments).IsMultimedia);

    [Fact]
    public void Job_StillWaits_WhileItsMessageOrItsFolderDoes()
    {
        var message = new ScheduledMessage("i", 1, "0912", "t", 2, 3, false, "f");
        var moved = message with { Id = "j", SendAtMillis = 9 };
        var group = message with { Address = "0912;0913", Attachments = null };

        Assert.True(new MmsSendJob(message).StillWaits([message]));
        Assert.True(new MmsSendJob(message).StillWaits([moved]));
        Assert.False(new MmsSendJob(message).StillWaits([]));
        Assert.False(new MmsSendJob(message).StillWaits([moved with { Attachments = "g" }]));
        Assert.True(new MmsSendJob(group).StillWaits([group]));
        // Two texts without a folder are not one message.
        Assert.False(new MmsSendJob(group).StillWaits([group with { Id = "j" }]));
        // It may be with the carrier already.
        Assert.False(new MmsSendJob(message, IsStored: true).StillWaits([message]));
    }

    [Fact]
    public void Job_IsBackIn_OnlyADraftWithItsContent()
    {
        var draft = new MessageDraft(1, "0912", "A", 2, "first\nsecond", 3);
        var text = new MmsSendJob(new ScheduledMessage("i", 1, "0912;0913", "first ", 2, 3, true), IsTakenBack: true);
        var photo = text with { Message = text.Message with { Attachments = "f" } };

        Assert.True(text.IsBackIn(draft));
        Assert.False(text.IsBackIn(draft with { Text = "something else" }));
        Assert.False((text with { IsTakenBack = false }).IsBackIn(draft));
        Assert.True(photo.IsBackIn(draft with { Attachments = "f" }));
        Assert.False(photo.IsBackIn(draft));
        Assert.False(photo.IsBackIn(draft with { Attachments = "g" }));
    }

    [Theory]
    [InlineData("+98 912 000 0001;09120000001;\u06F0\u06F9\u06F1\u06F2 000 0001", "+989120000001")]
    [InlineData("09120000001;09120000002", "09120000001;09120000002")]
    // The same last ten digits in two countries.
    [InlineData("+989120000001;+449120000001", "+989120000001;+449120000001")]
    [InlineData("3000;30001", "3000;30001")]
    [InlineData("a@example.com;a@example.com", "a@example.com")]
    // No address is left of a name in letters the carrier has none for; the others alone would leave somebody out.
    [InlineData("09120000001;\u0418\u0432\u0430\u043D", null)]
    [InlineData("+", null)]
    [InlineData("", null)]
    public void Recipients_ToSend(string to, string? expected) =>
        Assert.Equal(expected, MmsRecipients.ToSend(to.Split(';')) is { } people ? string.Join(';', people) : null);

    [Fact]
    public void ScheduledMessage_Recipients_AreTheOnesPutIn()
    {
        string[] people = ["+98 912 000 0000", "0913"];

        Assert.Equal(people, new ScheduledMessage("i", 1, ScheduledMessage.AddressOf(people), "t", 2, 3, true).Recipients);
    }
}
