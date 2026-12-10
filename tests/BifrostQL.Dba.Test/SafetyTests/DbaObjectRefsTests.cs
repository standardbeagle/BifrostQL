using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.SafetyTests;

/// <summary>
/// The table and index ref shapes every view shares (the Explorer, the advisor, index DDL):
/// one id per object, so a ref from one view opens in another.
/// </summary>
public sealed class DbaObjectRefsTests
{
    [Fact]
    public void Each_engine_has_one_table_and_index_shape()
    {
        DbaObjectRefs.SqlServerTable(5, 901578250).Build().Should().Be("mssql:d5:o901578250");
        DbaObjectRefs.SqlServerIndex(5, 901578250, 2).Build().Should().Be("mssql:d5:o901578250:i2");
        DbaObjectRefs.PostgresTable(16384, 24576).Build().Should().Be("pg:d16384:r24576");
        DbaObjectRefs.PostgresIndex(16384, 24576, 24580).Build().Should().Be("pg:d16384:r24576:i24580");
        DbaObjectRefs.MySqlTable("shop", "orders").Build().Should().Be(
            DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', "shop").Name('t', "orders").Build());
        DbaObjectRefs.MySqlIndex("shop", "orders", "ix").Build().Should().Be(
            DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', "shop").Name('t', "orders").Name('i', "ix").Build());
        DbaObjectRefs.SqliteTable("main", "orders").Build().Should().Be(
            DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('s', "main").Name('t', "orders").Build());
        DbaObjectRefs.SqliteIndex("main", "orders", "ix").Build().Should().Be(
            DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('s', "main").Name('t', "orders").Name('i', "ix").Build());
    }

    [Theory]
    [InlineData(BifrostDbProvider.SqlServer, "do", "doi")]
    [InlineData(BifrostDbProvider.PostgreSql, "dr", "dri")]
    [InlineData(BifrostDbProvider.MySql, "st", "sti")]
    [InlineData(BifrostDbProvider.Sqlite, "st", "sti")]
    public void Table_and_index_refs_carry_exactly_these_tags(BifrostDbProvider engine, string table, string index)
    {
        Tags(engine, TableRef(engine)).Should().Be(table);
        Tags(engine, IndexRef(engine)).Should().Be(index);
    }

    internal static string Tags(BifrostDbProvider engine, string id) =>
        string.Concat(DbaNodeRefCodec.Parse(id, engine).Segments.Select(s => s.Tag));

    private static string TableRef(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer => DbaObjectRefs.SqlServerTable(1, 2).Build(),
        BifrostDbProvider.PostgreSql => DbaObjectRefs.PostgresTable(1, 2).Build(),
        BifrostDbProvider.MySql => DbaObjectRefs.MySqlTable("a", "b").Build(),
        _ => DbaObjectRefs.SqliteTable("main", "b").Build(),
    };

    private static string IndexRef(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer => DbaObjectRefs.SqlServerIndex(1, 2, 3).Build(),
        BifrostDbProvider.PostgreSql => DbaObjectRefs.PostgresIndex(1, 2, 3).Build(),
        BifrostDbProvider.MySql => DbaObjectRefs.MySqlIndex("a", "b", "c").Build(),
        _ => DbaObjectRefs.SqliteIndex("main", "b", "c").Build(),
    };
}
