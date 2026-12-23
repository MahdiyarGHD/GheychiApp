using Gheychi.Core.Backup;
using Gheychi.Core.Folders;
using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class BackupMergeTests
{
    private static BackupMessage Message(string address, string body, long date = 1, int type = SmsStatusHelper.TypeInbox) =>
        new(address, body, date, type, Read: true, SmsStatusHelper.StatusNone);

    private static StoredSms Stored(long id, long threadId, BackupMessage message) => new(id, threadId, message);

    [Fact]
    public void Missing_LeavesOutWhatIsOnThePhone_HoweverItsNumberIsWritten()
    {
        var phone = new[] { Stored(1, 1, Message("09120000001", "a")) };
        var backup = new[]
        {
            Message("+989120000001", "a"),
            Message("+989120000001", "a", date: 2),
            Message("+989120000001", "b"),
            Message("+989120000001", "a", type: SmsStatusHelper.TypeSent),
            Message("+989120000002", "a")
        };

        Assert.Equal(backup[1..], BackupMerge.Missing(phone, backup));
    }

    // Restored as failed, so a second restore has to recognise it under its new type.
    [Fact]
    public void Missing_RecognisesAnUnsentMessageRestoredAsFailed()
    {
        var phone = new[] { Stored(1, 1, Message("1", "a", type: SmsStatusHelper.TypeFailed)) };

        Assert.Empty(BackupMerge.Missing(phone, [Message("1", "a", type: SmsStatusHelper.TypeOutbox)]));
    }

    // A long SMS can be cut in the middle of an emoji, and JSON cannot hold half of one.
    [Fact]
    public void Missing_RecognisesHalfAnEmoji_AfterAFileRoundTrip()
    {
        var message = Message("1", "x\uD83D");
        using var stream = new MemoryStream();
        BackupFile.Write(stream, new BackupData(1, [message], [], [], [], [], [], [], new BackupSettings()), null);

        var read = BackupFile.Read(stream.ToArray(), null).Messages;

        Assert.Empty(BackupMerge.Missing([Stored(1, 1, message)], read));
    }

    [Fact]
    public void Missing_LeavesOutTypesThePhoneDoesNotKnow() =>
        Assert.Empty(BackupMerge.Missing([], [Message("1", "a", type: 0), Message("1", "a", type: 99)]));

    [Fact]
    public void ThreadAddresses_PreferTheReceivedForm()
    {
        var addresses = BackupMerge.ThreadAddresses(
        [
            Stored(1, 7, Message("+989120000001", "a", type: SmsStatusHelper.TypeSent)),
            Stored(2, 7, Message("09120000001", "b")),
            Stored(3, 8, Message("BANK", "c", type: SmsStatusHelper.TypeSent)),
            Stored(4, 9, Message("", "d"))
        ]);

        Assert.Equal(new Dictionary<long, string> { [7] = "09120000001", [8] = "BANK" }, addresses);
    }

    [Fact]
    public void Marks_FindTheRowOfEachStarredOrReactedMessage()
    {
        var starred = Message("+989120000001", "a") with { Starred = true };
        var plain = Message("1", "b");
        var gone = Message("1", "c") with { Reaction = "👍" };
        var phone = new[] { Stored(5, 7, Message("09120000001", "a")), Stored(6, 8, plain) };

        var (row, message) = Assert.Single(BackupMerge.Marks(phone, [starred, plain, gone]));

        Assert.Equal(5, row.Id);
        Assert.Same(starred, message);
    }

    [Fact]
    public void Folders_AreMergedByIdThenByName()
    {
        var book = new FolderBook();
        var work = book.Add("Work", "work");
        book.SetMembership([1], work.Id, true);
        book.AddSmart(SmartFolder.Unread);

        var changed = book.Merge(
        [
            (new Folder("other-id", "work", "work"), [2]),
            (new Folder("new-id", "Family", "home"), [3]),
            (new Folder("smart-unread", "", "x", SmartFolder.Unread), []),
            (new Folder("smart-codes", "", "x", SmartFolder.Codes), []),
            (new Folder("blank", "  ", "x"), [4])
        ]);

        Assert.True(changed);
        Assert.Equal([1, 2], book.Members(work.Id).Order());
        Assert.Equal([3], book.Members("new-id"));
        Assert.Equal(4, book.Folders.Count);
        Assert.True(book.Has(SmartFolder.Codes));
    }

    [Fact]
    public void Folders_MergedTwice_ChangeNothingTheSecondTime()
    {
        var book = new FolderBook();
        (Folder, IReadOnlyCollection<long>)[] incoming = [(new Folder("a", "Family", "home"), [3])];

        Assert.True(book.Merge(incoming));
        Assert.False(book.Merge(incoming));
    }
}
