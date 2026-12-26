using Xunit;
namespace Gheychi.Infrastructure.Tests;
public sealed class SqliteRuntimeVersionTests
{
    [Fact]
    public void Native_runtime_contains_the_CVE_2025_6965_fix()
    {
        SQLitePCL.Batteries_V2.Init();
        Assert.True(SQLitePCL.raw.sqlite3_libversion_number() >= 3_050_002,
            "SQLite 3.50.2 or newer is required; upgrading the managed wrapper alone is insufficient.");
    }
}
