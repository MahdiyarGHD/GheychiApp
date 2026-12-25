using System.Diagnostics.CodeAnalysis;
using Gheychi.Core.Models;
using Gheychi.Core.Services;
using SQLite;

namespace Gheychi.Infrastructure.Data;

public sealed class TrashRepository : ITrashRepository
{
    private readonly SQLiteAsyncConnection _db;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public TrashRepository(string databasePath)
    {
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        _db = new SQLiteAsyncConnection(databasePath, SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex);
    }

    [DynamicDependency(SqliteEntity.Members, typeof(TrashMessageEntity))]
    private async Task EnsureInitializedAsync()
    {
        if (_initialized)
            return;

        await _initLock.WaitAsync();
        try
        {
            if (!_initialized)
            {
                await _db.CreateTableAsync<TrashMessageEntity>();
                _initialized = true;
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<bool> AddAsync(IReadOnlyCollection<TrashedMessage> messages)
    {
        if (messages.Count == 0)
            return true;

        try
        {
            await EnsureInitializedAsync();
            // One transaction: a conversation of hundreds of messages is kept whole or not at all.
            await _db.InsertAllAsync(messages.Select(m => new TrashMessageEntity
            {
                Address = m.Address,
                Body = m.Body,
                DateMs = m.DateMs,
                Type = m.Type,
                SubId = m.SubId,
                TrashedAtMs = m.TrashedAtMs,
                MmsFile = m.MmsFile
            }), runInTransaction: true);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Keeping deleted messages failed: {ex}");
            return false;
        }
    }

    public async Task<IReadOnlyList<TrashedMessage>> GetAllAsync()
    {
        try
        {
            await EnsureInitializedAsync();
            var entities = await _db.QueryAsync<TrashMessageEntity>("SELECT * FROM TrashMessage ORDER BY TrashedAtMs DESC");
            return entities.Select(e => new TrashedMessage(e.Id, e.Address, e.Body, e.DateMs, e.Type, e.SubId, e.TrashedAtMs, e.MmsFile)).ToList();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading the trash failed: {ex}");
            return Array.Empty<TrashedMessage>();
        }
    }

    public async Task DeleteAsync(IEnumerable<long> ids)
    {
        try
        {
            await EnsureInitializedAsync();
            foreach (var chunk in ids.Distinct().Chunk(400))
            {
                var where = $"Id IN ({string.Join(",", chunk.Select(_ => "?"))})";
                var args = chunk.Cast<object>().ToArray();
                await DeleteFilesAsync(where, args);
                await _db.ExecuteAsync($"DELETE FROM TrashMessage WHERE {where}", args);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Erasing from the trash failed: {ex}");
        }
    }

    public async Task DeleteAllAsync()
    {
        try
        {
            await EnsureInitializedAsync();
            await DeleteFilesAsync("1");
            await _db.DeleteAllAsync<TrashMessageEntity>();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Emptying the trash failed: {ex}");
        }
    }

    public async Task DeleteOlderThanAsync(DateTime cutoff)
    {
        try
        {
            await EnsureInitializedAsync();
            var cutoffMs = new DateTimeOffset(cutoff).ToUnixTimeMilliseconds();
            await DeleteFilesAsync("TrashedAtMs < ?", cutoffMs);
            await _db.ExecuteAsync("DELETE FROM TrashMessage WHERE TrashedAtMs < ?", cutoffMs);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Erasing old trash failed: {ex}");
        }
    }

    // Before the rows: a row whose file is gone still brings back its text, a file no row names would stay for good.
    private async Task DeleteFilesAsync(string where, params object[] args)
    {
        foreach (var entity in await _db.QueryAsync<TrashMessageEntity>($"SELECT * FROM TrashMessage WHERE MmsFile IS NOT NULL AND {where}", args))
        {
            try
            {
                File.Delete(entity.MmsFile!);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Deleting a trashed attachment failed: {ex.GetType().Name}");
            }
        }
    }
}
