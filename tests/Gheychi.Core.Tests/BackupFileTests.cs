using Gheychi.Core.Backup;
using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class BackupFileTests
{
    private static readonly BackupData Sample = new(
        1_700_000_000_000,
        [
            new BackupMessage("+989120000001", "سلام 👋", 1_600_000_000_000, SmsStatusHelper.TypeInbox, Read: false, SmsStatusHelper.StatusNone, Starred: true),
            new BackupMessage("09120000001", "Hi", 1_600_000_001_000, SmsStatusHelper.TypeSent, Read: true, SmsStatusHelper.StatusComplete, Reaction: "❤️", ReactionFromMe: true)
        ],
        Pinned: ["+989120000001"],
        Archived: ["BANK"],
        Folders: [new BackupFolder("f1", "کار", "work", null, ["BANK"])],
        Drafts: [new BackupDraft("BANK", "Bank", "نیمه‌کاره", 5)],
        Blocked: ["1000"],
        Trusted: ["2000"],
        new BackupSettings { Language = "fa", TextSize = 2, SpamThreshold = 0.7f, ShowQuickReplies = true, QuickReplies = "ممنون!\nOK", MmsAutoDownload = false });

    private static byte[] Write(string? password)
    {
        using var stream = new MemoryStream();
        BackupFile.Write(stream, Sample, password);
        return stream.ToArray();
    }

    private static BackupError ErrorOf(Action read) => Assert.Throws<BackupException>(read).Error;

    [Theory]
    [InlineData(null)]
    [InlineData("رمز 123")]
    public void WrittenFile_ReadsBackTheSame(string? password)
    {
        var file = Write(password);

        Assert.Equal(password is not null, BackupFile.IsEncrypted(file));
        Assert.Equivalent(Sample, BackupFile.Read(file, password), strict: true);
    }

    [Fact]
    public void EncryptedFiles_OfTheSameData_Differ() => Assert.NotEqual(Write("a"), Write("a"));

    [Theory]
    [InlineData("wrong")]
    [InlineData("")]
    [InlineData(null)]
    public void WrongPassword_IsReported(string? password)
    {
        var file = Write("right");

        Assert.Equal(BackupError.WrongPassword, ErrorOf(() => BackupFile.Read(file, password)));
    }

    [Fact]
    public void EncryptedFile_ChangedAnywhere_IsRejected()
    {
        var file = Write("p");
        foreach (var index in new[] { 9, 20, 30, 45, file.Length - 1 })
        {
            var changed = (byte[])file.Clone();
            changed[index] ^= 1;
            Assert.Throws<BackupException>(() => BackupFile.Read(changed, "p"));
        }
    }

    [Fact]
    public void PlainFile_CutShortOrChanged_IsDamaged()
    {
        var file = Write(null);

        Assert.Equal(BackupError.Damaged, ErrorOf(() => BackupFile.Read(file[..(file.Length / 2)], null)));
        Assert.Equal(BackupError.Damaged, ErrorOf(() => BackupFile.Read(file[..9], null)));

        // The checksum at the end of the compressed data catches a change the text itself would hide.
        var changed = (byte[])file.Clone();
        changed[^6] ^= 1;
        Assert.Equal(BackupError.Damaged, ErrorOf(() => BackupFile.Read(changed, null)));
    }

    [Fact]
    public void EncryptedFile_CutInItsHeader_IsDamaged() =>
        Assert.Equal(BackupError.Damaged, ErrorOf(() => BackupFile.Read(Write("p")[..20], "p")));

    [Fact]
    public void OtherFiles_AreNotBackups()
    {
        Assert.Equal(BackupError.NotABackup, ErrorOf(() => BackupFile.IsEncrypted([])));
        Assert.Equal(BackupError.NotABackup, ErrorOf(() => BackupFile.Read("<smses></smses>"u8.ToArray(), null)));
    }

    [Fact]
    public void NewerFormat_IsReported()
    {
        var file = Write(null);
        file[7]++;

        Assert.Equal(BackupError.NewerVersion, ErrorOf(() => BackupFile.Read(file, null)));
    }
}
