using System.Diagnostics.CodeAnalysis;

namespace Gheychi.Infrastructure.Data;

internal static class SqliteEntity
{
    // sqlite-net maps a table class by reflection: its public properties are the columns, and rows are created through
    // the parameterless constructor. Native AOT keeps that metadata only for members something marks as reflected;
    // without it sqlite-net sees a class with no properties ("Cannot create a table without columns") and every write
    // fails. Each repository marks its tables with [DynamicDependency(SqliteEntity.Members, typeof(...))] where it
    // creates them; an attribute on the class itself is not enough.
    public const DynamicallyAccessedMemberTypes Members =
        DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor;
}
