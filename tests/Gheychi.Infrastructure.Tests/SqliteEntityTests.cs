using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Gheychi.Infrastructure.Data;
using SQLite;
using Xunit;

namespace Gheychi.Infrastructure.Tests;

public sealed class SqliteEntityTests
{
    // A table class without a DynamicDependency works in every test and in the CoreCLR build, and fails only under
    // Native AOT, where sqlite-net then sees no columns and every write fails silently.
    [Fact]
    public void EveryTableClass_IsKeptForReflection()
    {
        var assembly = typeof(MessageMetadataRepository).Assembly;
        var tables = assembly.GetTypes().Where(t => t.GetCustomAttribute<TableAttribute>() is not null).ToHashSet();
        var kept = assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetCustomAttributes<DynamicDependencyAttribute>())
            .Where(a => a.MemberTypes.HasFlag(DynamicallyAccessedMemberTypes.PublicProperties)
                && a.MemberTypes.HasFlag(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor))
            .Select(a => a.Type)
            .ToHashSet();

        Assert.NotEmpty(tables);
        Assert.Empty(tables.Except(kept!).Select(t => t.Name));
    }
}
