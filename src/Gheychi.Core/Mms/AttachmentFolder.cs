using System.Text.Json;

namespace Gheychi.Core.Mms;

/// <param name="File">Its file in the folder; see <see cref="AttachmentFolder.PathOf"/>.</param>
/// <param name="Name">What the user and the recipient see.</param>
public sealed record AttachmentItem(string File, string Name, string ContentType, long Size)
{
    public MmsAttachmentKind Kind => MmsAttachmentKinds.Of(ContentType, Name);
}

/// <summary>
/// The attachments of a draft or a waiting message, copied into a private folder: what was picked can be read only while
/// the app is open. The folder has a list of its items, <c>items.json</c>; a file that is not on it was never finished.
/// </summary>
public sealed class AttachmentFolder
{
    private const string ListName = "items.json";

    private readonly string _path;
    private readonly Lock _changing = new();

    private AttachmentFolder(string root, string id, IReadOnlyList<AttachmentItem> items)
    {
        _path = Path.Combine(root, id);
        Id = id;
        Items = items;
    }

    public string Id { get; }

    /// <summary>In the order they were added. A change makes a new list, so this one can be read from any thread.</summary>
    public IReadOnlyList<AttachmentItem> Items { get; private set; }

    public static AttachmentFolder Create(string root)
    {
        var folder = new AttachmentFolder(root, Guid.NewGuid().ToString("N"), []);
        Directory.CreateDirectory(folder._path);
        folder.Save([]);
        return folder;
    }

    /// <summary>Null when the folder is gone or damaged, or when the id is not one of <see cref="Create"/>.</summary>
    public static AttachmentFolder? Open(string root, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _))
            return null;

        try
        {
            using var stream = File.OpenRead(Path.Combine(root, id, ListName));
            var folder = new AttachmentFolder(root, id, JsonSerializer.Deserialize(stream, MmsJsonContext.Default.ListAttachmentItem)!);
            // Only names that Add gives, so that a damaged list cannot lead out of the folder.
            return folder.Items.All(i => Guid.TryParseExact(i.File, "N", out _) && new FileInfo(folder.PathOf(i)).Length == i.Size)
                ? folder
                : null;
        }
        catch
        {
            return null;
        }
    }

    public string PathOf(AttachmentItem item) => Path.Combine(_path, item.File);

    /// <summary>
    /// Saved before it returns. When <paramref name="write"/> throws, nothing is kept and the exception goes on.
    /// </summary>
    /// <param name="name">As the other app gave it; folders and control characters are taken off.</param>
    public AttachmentItem Add(string name, string contentType, Action<Stream> write)
    {
        var file = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_path, file);
        try
        {
            using (var stream = File.Create(path))
                write(stream);

            var item = new AttachmentItem(file, PlainName(name), contentType, new FileInfo(path).Length);
            lock (_changing)
                Save([.. Items, item]);
            return item;
        }
        catch
        {
            // Without its folder the delete would throw and hide the reason.
            if (File.Exists(path))
                File.Delete(path);
            throw;
        }
    }

    public void Remove(AttachmentItem item)
    {
        lock (_changing)
            Save(Items.Where(i => i != item).ToList());
        File.Delete(PathOf(item));
    }

    public void Delete()
    {
        if (Directory.Exists(_path))
            Directory.Delete(_path, recursive: true);
    }

    /// <summary>
    /// Deletes the folders no draft or waiting message names. One changed within the last hour stays: it may belong to a
    /// message that is being written right now.
    /// </summary>
    /// <param name="inUse">Also the folders being sent: such a message can have been written long ago.</param>
    public static void DeleteUnused(string root, IReadOnlySet<string> inUse, DateTime nowUtc)
    {
        if (!Directory.Exists(root))
            return;

        foreach (var path in Directory.GetDirectories(root))
        {
            if (inUse.Contains(Path.GetFileName(path)) || Directory.GetLastWriteTimeUtc(path) > nowUtc.AddHours(-1))
                continue;

            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Tried again the next time.
            }
        }
    }

    private void Save(List<AttachmentItem> items)
    {
        var path = Path.Combine(_path, ListName);
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
            JsonSerializer.Serialize(stream, items, MmsJsonContext.Default.ListAttachmentItem);
        File.Move(temp, path, overwrite: true);
        Items = items;
    }

    private static string PlainName(string name)
    {
        name = string.Concat(name[(name.LastIndexOfAny(['/', '\\']) + 1)..].Where(c => !char.IsControl(c)));
        return name is "" or "." or ".." ? "file" : name;
    }
}
