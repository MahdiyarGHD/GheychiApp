using System.Text;
using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class MmsConversationTests
{
    private const string Sara = "+989120000001";
    private const string Reza = "+989120000002";
    private const string Own = "+989120000009";

    // Also when the SIM holds another number than its own, as after moving a number to it.
    [Fact]
    public void Participants_TheOnlyRecipientIsThePhone()
    {
        Assert.Equal([Sara], MmsConversation.Participants(Sara, [Own], [], []));
        Assert.Equal([Sara], MmsConversation.Participants(Sara, [Own], [], [Reza]));
        Assert.Equal([Sara], MmsConversation.Participants(Sara, [], [Own], []));
    }

    [Fact]
    public void Participants_LeavesOutThePhoneHoweverItsNumberIsWritten() =>
        Assert.Equal([Sara, Reza], MmsConversation.Participants(Sara, ["09120000009", Reza], [], [Own]));

    [Fact]
    public void Participants_OneToAndACc_IsNotTakenForThePhone() =>
        Assert.Equal([Sara, Own, Reza], MmsConversation.Participants(Sara, [Own], [Reza], []));

    [Fact]
    public void Participants_NamesEachPersonOnce() =>
        Assert.Equal([Sara, "a@example.com"],
            MmsConversation.Participants(Sara, ["09120000001", "a@example.com", "A@example.com", " "], [Own], [Own]));

    [Fact]
    public void Participants_AMessageToOneself_IsWithOneself() =>
        Assert.Equal([Own], MmsConversation.Participants(Own, [Own], [], [Own]));

    [Fact]
    public void Participants_WithoutSender_IsNeverEmpty()
    {
        Assert.Equal([MmsConversation.UnknownSender], MmsConversation.Participants(null, [Own], [], []));
        Assert.Equal([MmsConversation.UnknownSender], MmsConversation.Participants(" ", [], [], []));
        Assert.Equal([Reza], MmsConversation.Participants(null, [Own, Reza], [], [Own]));
    }

    // A message put back from the trash names the phone by the token, so the one other member is not taken for it.
    [Fact]
    public void Participants_TheTokenIsNobodyButCounts()
    {
        Assert.Equal([Sara, Reza], MmsConversation.Participants(Sara, [MmsConversation.Self, Reza], [], []));
        Assert.Equal([Sara], MmsConversation.Participants(Sara, [MmsConversation.Self], [], [Own]));
        Assert.Equal([Reza], MmsConversation.Participants(MmsConversation.Self, [Own, Reza], [], [Own]));
    }

    [Fact]
    public void Participants_AreLimited() =>
        Assert.Equal(MmsConversation.MaxPeople,
            MmsConversation.Participants(Sara, Enumerable.Range(0, 5000).Select(i => $"+98913{i:0000000}").ToList(), [], []).Count);

    [Theory]
    [InlineData("http://mmsc.example/?id=", "T1", true, "http://mmsc.example/?id=T1")]
    [InlineData("http://mmsc.example/?id=", "T1", false, "http://mmsc.example/?id=")]
    [InlineData("http://mmsc.example/T1", "T1", true, "http://mmsc.example/T1")]
    [InlineData("http://mmsc.example/?id=", null, true, "http://mmsc.example/?id=")]
    [InlineData("http://mmsc.example/?id=", "dDE=", true, "http://mmsc.example/?id=dDE=")]
    [InlineData("http://mmsc.example/?id=dDE=", "dDE=", true, "http://mmsc.example/?id=dDE=")]
    public void Location_GetsTheIdOnlyWhereItIsMissing(string location, string? id, bool append, string expected) =>
        Assert.Equal(expected, MmsConversation.Location(location, id, append));

    [Theory]
    [InlineData("عکس‌های سفر")]
    [InlineData("Photos 😀")]
    [InlineData("Grüße")]
    [InlineData("+989120000001")]
    public void Subject_ComesBackFromItsOctets(string subject)
    {
        var stored = MmsConversation.SubjectToStore(subject);

        Assert.All(stored, c => Assert.InRange(c, '\0', '\u00FF'));
        Assert.Equal(subject, MmsConversation.SubjectFromStore(stored, 106));
        Assert.Equal(subject, MmsConversation.SubjectFromStore(stored, 0));
    }

    [Fact]
    public void Subject_StoredByAnotherAppInItsOwnWay_IsStillRead()
    {
        Assert.Equal("سلام", MmsConversation.SubjectFromStore("سلام", 106));
        Assert.Equal("Grüße", MmsConversation.SubjectFromStore("Grüße", 106));
        Assert.Equal("Grüße", MmsConversation.SubjectFromStore("Grüße", 4));
        Assert.Null(MmsConversation.SubjectFromStore("", 106));
        Assert.Null(MmsConversation.SubjectFromStore(null, 0));
    }

    [Fact]
    public void Body_IsTheSubjectThenTheTexts()
    {
        Assert.Equal("Trip\nDay one\nDay two", MmsConversation.Body("Trip", ["Day one", " ", "Day two"]));
        Assert.Equal("Day one", MmsConversation.Body(null, ["Day one"]));
        Assert.Equal(string.Empty, MmsConversation.Body(" ", []));
    }

    [Fact]
    public void ToStore_KeepsShortTextAndPhotos()
    {
        var text = new MmsPart("text/plain", null, null, Encoding.UTF8.GetBytes("سلام"), "utf-8");
        var photo = new MmsPart("image/jpeg", "a.jpg", null, new byte[500_000]);

        Assert.Equal([text, photo], MmsConversation.ToStore([text, photo]));
    }

    [Fact]
    public void ToStore_MakesAFileOfTextThatIsTooLongForTheStore()
    {
        var stored = Assert.Single(MmsConversation.ToStore([new MmsPart("text/plain", null, null, new byte[200_000], "utf-8")]));

        Assert.False(stored.IsText);
        Assert.Equal("text.txt", stored.Name);
        Assert.Equal(200_000, stored.Data.Length);
        Assert.False(MmsConversation.ToStore([new MmsPart("application/smil", null, null, new byte[200_000])])[0].IsSmil);
    }

    // The chat lays out all the text of a message at once, however many parts it comes in.
    [Fact]
    public void ToStore_LimitsTheTextOfTheWholeMessage()
    {
        var parts = Enumerable.Range(0, 100).Select(_ => new MmsPart("text/plain", null, null, new byte[100 * 1024], "utf-8")).ToList();
        parts.Add(new MmsPart("application/smil", null, null, new byte[1000]));

        var stored = MmsConversation.ToStore(parts);

        Assert.Equal(parts.Count, stored.Count);
        Assert.True(stored[0].IsText);
        Assert.DoesNotContain(stored.Skip(1), p => p.IsText);
        Assert.True(stored[^1].IsSmil);
        Assert.Equal(parts.Sum(p => p.Data.Length), stored.Sum(p => p.Data.Length));
    }

    // Stored by another app, which has no such limit.
    [Fact]
    public void Body_IsLimited()
    {
        var body = MmsConversation.Body("Trip", Enumerable.Repeat(new string('a', 100_000), 100));

        Assert.StartsWith("Trip\naaa", body);
        Assert.Equal(MmsConversation.MaxBodyChars + 1, body.Length);
    }

    [Fact]
    public void Cut_NeverSplitsACharacter()
    {
        Assert.Equal("ab😀", MmsConversation.Cut("ab😀", 4));
        Assert.Equal("ab\u2026", MmsConversation.Cut("ab😀c", 3));
        Assert.Equal("ab😀\u2026", MmsConversation.Cut("ab😀c", 4));
    }

    [Fact]
    public void ToStore_KnowsAContactSentAsText()
    {
        var stored = Assert.Single(MmsConversation.ToStore([new MmsPart("text/plain", null, null, "BEGIN:VCARD\r\nFN:Sara\r\nEND:VCARD"u8.ToArray(), "utf-8")]));

        Assert.Equal(MmsAttachmentKind.Contact, MmsAttachmentKinds.Of(stored.ContentType, stored.Name));
    }

    [Fact]
    public void OwnNumber_IsBelievedFromTwoPeople()
    {
        var learnt = new LearntNumber().With(Own, Sara);
        Assert.Null(learnt.Number);
        Assert.Null(learnt.With(Own, "09120000001").Number);

        learnt = LearntNumber.FromSetting(learnt.ToSetting()).With("09120000009", Reza);
        Assert.Equal([Sara], MmsConversation.Participants(Sara, [Own], ["09120000009"], [learnt.Number!]));
        Assert.Equal(learnt, LearntNumber.FromSetting(learnt.ToSetting()));
    }

    // To: someone else, Bcc: this phone.
    [Fact]
    public void OwnNumber_OneMessageDoesNotReplaceIt()
    {
        var known = new LearntNumber().With(Own, Sara).With(Own, Reza);

        var doubted = known.With(Reza, Sara);
        Assert.Equal(known.Number, doubted.Number);
        // The right number once more, and the other claim starts over.
        Assert.Equal(known, doubted.With(Own, Sara));
        // A number that moved to another SIM is learnt again.
        Assert.NotEqual(known.Number, doubted.With(Reza, "+989120000003").Number);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("+989120000009")]
    public void OwnNumber_AnUnreadableSettingIsNone(string? setting) => Assert.Null(LearntNumber.FromSetting(setting).Number);

    [Fact]
    public void NextSim_TriesEachInTurn()
    {
        Assert.Equal(-1, MmsTransfer.NextSim([], 4));
        Assert.Equal(4, MmsTransfer.NextSim([4], 4));
        Assert.Equal(4, MmsTransfer.NextSim([4, 7], -1));
        Assert.Equal(7, MmsTransfer.NextSim([4, 7], 4));
        Assert.Equal(4, MmsTransfer.NextSim([4, 7], 7));
    }

    private const long Now = 1_790_000_000_000;
    private static readonly long TenMinutes = (long)MmsTransfer.DownloadLimit.TotalMilliseconds;

    [Fact]
    public void Download_RunsUntilItsTimeIsUpOrThePhoneRestarts()
    {
        var download = new MmsTransfer(5_000_000, 7, ByHand: false);

        Assert.Equal(MmsDownloadState.Downloading, MmsTransfer.StateOf(download, 0, Now, 5_000_000, 7));
        Assert.Equal(MmsDownloadState.Downloading, MmsTransfer.StateOf(download, 0, Now, 5_000_000 + TenMinutes - 1, 7));
        Assert.Equal(MmsDownloadState.Failed, MmsTransfer.StateOf(download, 0, Now, 5_000_000 + TenMinutes, 7));
        Assert.Equal(MmsDownloadState.Failed, MmsTransfer.StateOf(download, 0, Now, 5_000_001, 8));
        // A phone that does not count its starts: the clock began again.
        Assert.Equal(MmsDownloadState.Failed, MmsTransfer.StateOf(download, 0, Now, 60_000, 7));
        Assert.Equal(MmsDownloadState.Failed, MmsTransfer.StateOf(download with { Failure = 4 }, 0, Now, 5_000_001, 7));
    }

    [Fact]
    public void Download_ThatNeverStarted_WaitsUntilItExpires()
    {
        Assert.Equal(MmsDownloadState.Waiting, MmsTransfer.StateOf(null, 0, Now, 1, 1));
        Assert.Equal(MmsDownloadState.Waiting, MmsTransfer.StateOf(null, Now + 1, Now, 1, 1));
        Assert.Equal(MmsDownloadState.Expired, MmsTransfer.StateOf(null, Now, Now, 1, 1));
        Assert.Equal(MmsDownloadState.Expired, MmsTransfer.StateOf(new MmsTransfer(0, 1, true, 404), Now, Now, 1, 1));
        // Asked for in time: the answer may still bring it.
        Assert.Equal(MmsDownloadState.Downloading, MmsTransfer.StateOf(new MmsTransfer(0, 1, true), Now, Now, 1, 1));
    }

    [Fact]
    public void Transfer_ComesBackFromItsSetting()
    {
        foreach (var transfer in new[] { new MmsTransfer(5_000_000, 7, false), new MmsTransfer(1, 0, true, 404, 3) })
            Assert.Equal(transfer, MmsTransfer.FromSetting(transfer.ToSetting()));

        Assert.All(new[] { null, "", "1|2|1|0", "a|2|1|0|1", "1|2|1|x|1", "1|2|1|0|x" }, s => Assert.Null(MmsTransfer.FromSetting(s)));
    }
}
