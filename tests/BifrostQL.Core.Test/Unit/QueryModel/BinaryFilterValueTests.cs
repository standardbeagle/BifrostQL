using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.Sqlite;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// A binary column reads as base64, so a filter or key lookup names its value in base64. The
/// comparison must bind the bytes that text names: binding the text itself compared a binary
/// column with a string, which found nothing on every engine (TypeMuseum: GraphQL <c>_eq</c> and
/// OData <c>eq</c> matched no row, RESP could not address a binary-keyed row, gRPC Get answered
/// NOT_FOUND).
/// </summary>
public sealed class BinaryFilterValueTests
{
    public static IEnumerable<object[]> Engines =>
    [
        [SqlServerDialect.Instance, "varbinary"],
        [PostgresDialect.Instance, "bytea"],
        [MySqlDialect.Instance, "varbinary"],
        [SqliteDialect.Instance, "BLOB"],
    ];

    [Theory]
    [MemberData(nameof(Engines))]
    public void Eq_on_a_binary_column_binds_the_bytes_the_base64_names(ISqlDialect dialect, string type)
    {
        var parameters = new SqlParameterCollection();
        var result = TableFilter.GetSingleFilterParameterized(dialect, parameters, "t", "k", "_eq", "3q0=", type);

        result.Parameters.Should().ContainSingle().Which.Value.Should().BeEquivalentTo(new byte[] { 0xDE, 0xAD });
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void In_and_between_on_a_binary_column_bind_each_value_as_bytes(ISqlDialect dialect, string type)
    {
        var inList = TableFilter.GetSingleFilterParameterized(dialect, new SqlParameterCollection(), "t", "k", "_in",
            new object?[] { "AA==", "3q0=" }, type);
        inList.Parameters.Select(p => p.Value).Should().BeEquivalentTo(new object[] { new byte[] { 0 }, new byte[] { 0xDE, 0xAD } },
            o => o.WithStrictOrdering());

        var between = TableFilter.GetSingleFilterParameterized(dialect, new SqlParameterCollection(), "t", "k", "_between",
            new object?[] { "", "/w==" }, type);
        between.Parameters.Select(p => p.Value).Should().BeEquivalentTo(new object[] { Array.Empty<byte>(), new byte[] { 0xFF } },
            o => o.WithStrictOrdering());
    }

    [Fact]
    public void A_string_column_keeps_a_base64_looking_value_as_text()
    {
        var result = TableFilter.GetSingleFilterParameterized(PostgresDialect.Instance, new SqlParameterCollection(), "t", "name", "_eq", "3q0=", "text");

        result.Parameters.Should().ContainSingle().Which.Value.Should().Be("3q0=");
    }

    [Fact]
    public void A_binary_value_that_is_not_base64_reaches_the_engine_unchanged()
    {
        // PostgreSQL's \x hex form is not base64: the engine parses it, as a write leaves it.
        var result = TableFilter.GetSingleFilterParameterized(PostgresDialect.Instance, new SqlParameterCollection(), "t", "k", "_eq", "\\xdead", "bytea");

        result.Parameters.Should().ContainSingle().Which.Value.Should().Be("\\xdead");
    }

    [Fact]
    public void A_like_filter_on_a_binary_column_is_not_decoded()
    {
        var result = TableFilter.GetSingleFilterParameterized(SqliteDialect.Instance, new SqlParameterCollection(), "t", "k", "_contains", "3q0=", "BLOB");

        result.Parameters.Should().ContainSingle().Which.Value.Should().BeOfType<string>();
    }

    /// <summary>
    /// <c>timestamp</c> is SQL Server's row version, whose value reads as base64, and a date-time
    /// everywhere else. "20240131" is valid base64, so decoding it there would compare with bytes.
    /// </summary>
    [Fact]
    public void A_timestamp_is_binary_on_SqlServer_only()
    {
        object? Bound(ISqlDialect dialect, string value) => TableFilter.GetSingleFilterParameterized(
            dialect, new SqlParameterCollection(), "t", "stamp", "_eq", value, "timestamp").Parameters.Single().Value;

        Bound(SqlServerDialect.Instance, "AAAAAAAAB9E=").Should().BeEquivalentTo(new byte[] { 0, 0, 0, 0, 0, 0, 7, 0xD1 });
        foreach (var dialect in new ISqlDialect[] { PostgresDialect.Instance, MySqlDialect.Instance, SqliteDialect.Instance })
            Bound(dialect, "20240131").Should().Be("20240131", dialect.GetType().Name);
    }
}
