using Gheychi.Core.Models;
using Gheychi.Infrastructure.Data;
using SQLite;
using Xunit;

namespace Gheychi.Infrastructure.Tests;

public sealed class TrashRepositoryTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"gheychi_trash_test_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        try
        {
            if (File.Exists(_dbPath))
                File.Delete(_dbPath);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task GetAllAsync_ReturnsEveryFieldNewestTrashedFirst()
    {
        var repository = new TrashRepository(_dbPath);
        var older = new TrashedMessage(1, "+989121234567", "older", 1000, 1, 2, 5000);
        var newer = new TrashedMessage(2, "Bank", "newer", 900, 2, 1, 6000);
        Assert.True(await repository.AddAsync([older, newer]));

        Assert.Equal([newer, older], await repository.GetAllAsync());
    }

    [Fact]
    public async Task DatabaseOfAnOlderVersion_KeepsItsRowsAndTakesNewOnes()
    {
        var old = new SQLiteAsyncConnection(_dbPath);
        await old.CreateTableAsync<OldTrashMessage>();
        await old.InsertAsync(new OldTrashMessage { Address = "Bank", Body = "before", DateMs = 900, Type = 1, SubId = 1, TrashedAtMs = 5000 });
        await old.CloseAsync();

        var repository = new TrashRepository(_dbPath);
        var photo = new TrashedMessage(2, "+989121234567", "Photo", 1000, 1, 2, 6000, "/no_backup/mms/trash/a.mms");
        Assert.True(await repository.AddAsync([photo]));

        Assert.Equal([photo, new TrashedMessage(1, "Bank", "before", 900, 1, 1, 5000)], await repository.GetAllAsync());
    }

    [Fact]
    public async Task OlderVersion_ReadsAndWritesTheNewTable()
    {
        var repository = new TrashRepository(_dbPath);
        Assert.True(await repository.AddAsync([new TrashedMessage(1, "+989121234567", "Photo", 1000, 1, 2, 6000, "/no_backup/mms/trash/a.mms")]));

        // What the version before MMS does with the table when it starts, lists and adds.
        var old = new SQLiteAsyncConnection(_dbPath);
        await old.CreateTableAsync<OldTrashMessage>();
        var row = Assert.Single(await old.QueryAsync<OldTrashMessage>("SELECT * FROM TrashMessage ORDER BY TrashedAtMs DESC"));
        Assert.Equal("Photo", row.Body);
        await old.InsertAsync(new OldTrashMessage { Address = "Bank", Body = "after", DateMs = 900, Type = 1, SubId = 1, TrashedAtMs = 7000 });
        await old.CloseAsync();

        Assert.Equal([null, "/no_backup/mms/trash/a.mms"], (await repository.GetAllAsync()).Select(m => m.MmsFile));
    }

    [Fact]
    public async Task ErasingMessages_DeletesTheirFilesAndNoOthers()
    {
        var folder = Directory.CreateTempSubdirectory("gheychi_trash_test_").FullName;
        try
        {
            string NewFile(string name)
            {
                var path = Path.Combine(folder, name);
                File.WriteAllText(path, name);
                return path;
            }

            TrashedMessage Message(long id, long trashedAtMs, string? file) => new(id, "+989121234567", "text", 1000, 1, 1, trashedAtMs, file);

            var repository = new TrashRepository(_dbPath);
            Assert.True(await repository.AddAsync(
            [
                Message(1, 1000, NewFile("expired")),
                Message(2, 5000, NewFile("erased")),
                Message(3, 5000, null),
                Message(4, 5000, Path.Combine(folder, "gone", "already")),
                Message(5, 5000, NewFile("kept"))
            ]));
            string[] Files() => Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).Order().ToArray();

            await repository.DeleteOlderThanAsync(DateTimeOffset.FromUnixTimeMilliseconds(2000).LocalDateTime);
            Assert.Equal(["erased", "kept"], Files());

            await repository.DeleteAsync([2, 3, 4]);
            Assert.Equal(["kept"], Files());
            Assert.Equal(5, Assert.Single(await repository.GetAllAsync()).Id);

            await repository.DeleteAllAsync();
            Assert.Empty(Files());
            Assert.Empty(await repository.GetAllAsync());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The table as the app's version before MMS declares it.</summary>
    [Table("TrashMessage")]
    public sealed class OldTrashMessage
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
    }
}
