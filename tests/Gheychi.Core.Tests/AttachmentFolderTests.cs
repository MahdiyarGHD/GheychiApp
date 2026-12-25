using Gheychi.Core.Mms;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class AttachmentFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gheychi-attach-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string DirOf(AttachmentFolder folder) => Path.Combine(_root, folder.Id);

    private static AttachmentItem Add(AttachmentFolder folder, string name = "sea.jpg", string type = "image/jpeg", int size = 3) =>
        folder.Add(name, type, stream => stream.Write(new byte[size]));

    [Fact]
    public void AddThenOpen_GivesTheItemsInOrder()
    {
        var folder = AttachmentFolder.Create(_root);
        var photo = Add(folder, size: 5);
        var contact = Add(folder, "سارا.vcf", "text/x-vcard");

        var opened = AttachmentFolder.Open(_root, folder.Id);

        Assert.NotNull(opened);
        Assert.Equal(folder.Id, opened.Id);
        Assert.Equal([photo, contact], opened.Items);
        Assert.Equal([photo, contact], folder.Items);
        Assert.Equal(5, photo.Size);
        Assert.Equal(new byte[5], File.ReadAllBytes(opened.PathOf(photo)));
        Assert.Equal("سارا.vcf", opened.Items[1].Name);
        Assert.Equal(MmsAttachmentKind.Contact, opened.Items[1].Kind);
    }

    [Fact]
    public void Open_NewFolder_IsEmpty() => Assert.Empty(AttachmentFolder.Open(_root, AttachmentFolder.Create(_root).Id)!.Items);

    // The app was ended while it copied a second photo and while it wrote the list.
    [Fact]
    public void Open_AfterACrash_HasWhatWasSaved()
    {
        var folder = AttachmentFolder.Create(_root);
        var photo = Add(folder);
        File.WriteAllBytes(Path.Combine(DirOf(folder), Guid.NewGuid().ToString("N")), [1]);
        File.WriteAllText(Path.Combine(DirOf(folder), "items.json.tmp"), "[{\"File\":");

        var opened = AttachmentFolder.Open(_root, folder.Id)!;
        Assert.Equal([photo], opened.Items);

        var next = Add(opened);
        Assert.Equal([photo, next], AttachmentFolder.Open(_root, folder.Id)!.Items);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../other")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:\\folder")]
    [InlineData("/folder")]
    public void Open_IdThatIsAPath_ReturnsNull(string id)
    {
        AttachmentFolder.Create(_root);
        // Everything such an id could lead to has a list, so only the check of the id can refuse it.
        File.WriteAllText(Path.Combine(_root, "items.json"), "[]");

        Assert.Null(AttachmentFolder.Open(_root, id));
        Assert.Null(AttachmentFolder.Open(Path.Combine(_root, "inner"), id));
    }

    [Fact]
    public void Open_GoneOrDamaged_ReturnsNull()
    {
        Assert.Null(AttachmentFolder.Open(_root, Guid.NewGuid().ToString("N")));

        var withoutFile = AttachmentFolder.Create(_root);
        File.Delete(withoutFile.PathOf(Add(withoutFile)));
        Assert.Null(AttachmentFolder.Open(_root, withoutFile.Id));

        var cutOff = AttachmentFolder.Create(_root);
        File.WriteAllBytes(cutOff.PathOf(Add(cutOff, size: 5)), new byte[2]);
        Assert.Null(AttachmentFolder.Open(_root, cutOff.Id));

        var folder = AttachmentFolder.Create(_root);
        foreach (var json in new[] { "", "null", "[null]", "[{}]", "[{\"File\":" })
        {
            File.WriteAllText(Path.Combine(DirOf(folder), "items.json"), json);
            Assert.Null(AttachmentFolder.Open(_root, folder.Id));
        }
    }

    // Remove deletes what the list names, so it must never name anything but an attachment.
    [Theory]
    [InlineData("../other.txt")]
    [InlineData("{root}/other.txt")]
    public void Open_ListNamesAnotherFile_ReturnsNull(string file)
    {
        var folder = AttachmentFolder.Create(_root);
        File.WriteAllText(Path.Combine(_root, "other.txt"), "");
        file = file.Replace("{root}", _root.Replace('\\', '/'));
        File.WriteAllText(
            Path.Combine(DirOf(folder), "items.json"),
            $$"""[{"File":"{{file}}","Name":"a","ContentType":"image/jpeg","Size":0}]""");

        Assert.Null(AttachmentFolder.Open(_root, folder.Id));
    }

    [Theory]
    [InlineData("DCIM/Camera/sea.jpg", "sea.jpg")]
    [InlineData("C:\\Users\\sea.jpg", "sea.jpg")]
    [InlineData("../../sea.jpg", "sea.jpg")]
    [InlineData("sea\r\n.jpg", "sea.jpg")]
    [InlineData("photos/", "file")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    public void Add_KeepsOnlyTheNameOfTheFile(string name, string expected)
    {
        var folder = AttachmentFolder.Create(_root);

        var item = Add(folder, name);

        Assert.Equal(expected, item.Name);
        Assert.Equal(DirOf(folder), Path.GetDirectoryName(folder.PathOf(item)));
        Assert.True(File.Exists(folder.PathOf(item)));
    }

    [Fact]
    public void Add_SameNameTwice_KeepsBoth()
    {
        var folder = AttachmentFolder.Create(_root);

        Assert.NotEqual(folder.PathOf(Add(folder)), folder.PathOf(Add(folder)));
        Assert.Equal(2, folder.Items.Count);
    }

    [Fact]
    public void Add_WriteFails_ThrowsAndKeepsNothing()
    {
        var folder = AttachmentFolder.Create(_root);

        Assert.Throws<InvalidOperationException>(() => folder.Add("big.mp4", "video/mp4", stream =>
        {
            stream.WriteByte(1);
            throw new InvalidOperationException();
        }));

        Assert.Empty(folder.Items);
        Assert.Equal(["items.json"], Directory.GetFiles(DirOf(folder)).Select(Path.GetFileName));
    }

    // Discarding a message cancels a copy that is still running and deletes its folder.
    [Fact]
    public void Add_CancelledAfterTheFolderIsGone_ThrowsTheCancellation()
    {
        var folder = AttachmentFolder.Create(_root);

        Assert.Throws<OperationCanceledException>(() => folder.Add("big.mp4", "video/mp4", stream =>
        {
            stream.Dispose();
            folder.Delete();
            throw new OperationCanceledException();
        }));
    }

    [Fact]
    public void Add_SeveralAtOnce_LosesNone()
    {
        var folder = AttachmentFolder.Create(_root);

        Parallel.For(0, 20, _ => Add(folder));

        Assert.Equal(20, AttachmentFolder.Open(_root, folder.Id)!.Items.Count);
    }

    [Fact]
    public void Remove_TakesTheItemAndItsFile()
    {
        var folder = AttachmentFolder.Create(_root);
        var first = Add(folder);
        var second = Add(folder);

        folder.Remove(first);

        Assert.Equal([second], folder.Items);
        Assert.Equal([second], AttachmentFolder.Open(_root, folder.Id)!.Items);
        Assert.False(File.Exists(folder.PathOf(first)));
    }

    [Fact]
    public void Delete_RemovesTheFolder_AlsoTwice()
    {
        var folder = AttachmentFolder.Create(_root);
        Add(folder);

        folder.Delete();
        folder.Delete();

        Assert.False(Directory.Exists(DirOf(folder)));
    }

    [Fact]
    public void DeleteUnused_KeepsWhatIsNamedOrNew()
    {
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        AttachmentFolder Aged(int minutes)
        {
            var folder = AttachmentFolder.Create(_root);
            Directory.SetLastWriteTimeUtc(DirOf(folder), now.AddMinutes(-minutes));
            return folder;
        }

        var named = Aged(600);
        var fresh = Aged(59);
        var unused = Aged(61);

        AttachmentFolder.DeleteUnused(_root, new HashSet<string> { named.Id }, now);

        Assert.True(Directory.Exists(DirOf(named)));
        Assert.True(Directory.Exists(DirOf(fresh)));
        Assert.False(Directory.Exists(DirOf(unused)));
    }

    [Fact]
    public void DeleteUnused_NothingAttachedYet_DoesNothing() =>
        AttachmentFolder.DeleteUnused(_root, new HashSet<string>(), DateTime.UtcNow);
}
