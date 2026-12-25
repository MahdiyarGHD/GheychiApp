using SQLite;

namespace Gheychi.Infrastructure.Data;

[Table("TrashMessage")]
public sealed class TrashMessageEntity
{
    [PrimaryKey, AutoIncrement]
    public long Id { get; set; }

    public string Address { get; set; } = string.Empty;

    public string Body { get; set; } = string.Empty;

    public long DateMs { get; set; }

    public int Type { get; set; }

    public int SubId { get; set; }

    [Indexed]
    public long TrashedAtMs { get; set; }

    /// <summary>
    /// Nullable, and added to an existing table by sqlite-net: an older version of the app, which has no such property,
    /// goes on reading and writing the same table.
    /// </summary>
    public string? MmsFile { get; set; }
}
