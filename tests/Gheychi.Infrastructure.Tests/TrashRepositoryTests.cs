using Gheychi.Core.Models;
using Gheychi.Infrastructure.Data;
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
}
