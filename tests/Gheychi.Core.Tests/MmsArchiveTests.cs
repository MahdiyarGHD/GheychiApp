using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class MmsArchiveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gheychi-mms-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_dir, "one.mms");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static readonly ArchivedMms Message = new(
        ["+989120000001", "+989120000002"], "+989120000003", "سفر “شمال”", 1_790_000_000_000, 1, 2, true,
        [
            new MmsPart("text/plain", null, "<text>", "سلام"u8.ToArray(), "utf-8"),
            new MmsPart("image/jpeg", "دریا.jpg", "<photo>", [0xFF, 0xD8, 0, 1, 2, 0xFF, 0xD9]),
            new MmsPart("application/pdf", "empty.pdf", null, [])
        ]);

    private static void AssertSame(ArchivedMms expected, ArchivedMms? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Recipients, actual.Recipients);
        Assert.Equal(expected.Parts.Select(p => p.Data), actual.Parts.Select(p => p.Data));
        Assert.Equal(
            expected.Parts.Select(p => (p.ContentType, p.Name, p.ContentId, p.Charset)),
            actual.Parts.Select(p => (p.ContentType, p.Name, p.ContentId, p.Charset)));
        Assert.Equal(expected with { Recipients = actual.Recipients, Parts = actual.Parts }, actual);
    }

    [Fact]
    public void WriteThenRead_GivesTheSameMessage()
    {
        MmsArchive.Write(FilePath, Message);

        AssertSame(Message, MmsArchive.Read(FilePath));
        Assert.Equal([FilePath], Directory.GetFiles(_dir));
    }

    [Fact]
    public void WriteThenRead_NoPartsAndNoNames()
    {
        var bare = new ArchivedMms([], null, null, 0, 2, -1, false, []);

        MmsArchive.Write(FilePath, bare);

        AssertSame(bare, MmsArchive.Read(FilePath));
    }

    [Fact]
    public void Write_OverAnOlderFile_ReplacesIt()
    {
        MmsArchive.Write(FilePath, Message);
        MmsArchive.Write(FilePath, Message with { Subject = "new", Parts = [] });

        Assert.Equal("new", MmsArchive.Read(FilePath)?.Subject);
    }

    [Fact]
    public void Write_ThatFails_ThrowsAndLeavesNothingBehind()
    {
        Directory.CreateDirectory(FilePath);

        Assert.ThrowsAny<Exception>(() => MmsArchive.Write(FilePath, Message));

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void Read_MissingFile_ReturnsNull() => Assert.Null(MmsArchive.Read(FilePath));

    [Fact]
    public void Read_CutOffAnywhereOrTooLong_ReturnsNull()
    {
        MmsArchive.Write(FilePath, Message);
        var bytes = File.ReadAllBytes(FilePath);

        for (var length = 0; length < bytes.Length; length++)
        {
            File.WriteAllBytes(FilePath, bytes[..length]);
            Assert.Null(MmsArchive.Read(FilePath));
        }

        File.WriteAllBytes(FilePath, [.. bytes, 0]);
        Assert.Null(MmsArchive.Read(FilePath));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("not json")]
    public void Read_HeaderWithoutAMessage_ReturnsNull(string header)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(FilePath, [.. BitConverter.GetBytes(header.Length), .. System.Text.Encoding.UTF8.GetBytes(header)]);

        Assert.Null(MmsArchive.Read(FilePath));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void Read_ImpossibleHeaderLength_ReturnsNull(int length)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(FilePath, [.. BitConverter.GetBytes(length), 1, 2, 3]);

        Assert.Null(MmsArchive.Read(FilePath));
    }
}
