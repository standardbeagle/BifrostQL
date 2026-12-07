using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// <c>_icontains</c> / <c>_istarts_with</c> / <c>_iends_with</c>: case-insensitive matching on
/// every dialect, with the same LIKE-wildcard escaping as <c>_contains</c>. PostgreSQL's LIKE is
/// case-sensitive on <c>text</c>, so <c>_contains: "smith"</c> misses "Smith" there; these
/// operators are the portable way to search.
/// </summary>
public sealed class CaseInsensitiveFilterOperatorTests
{
    public static IEnumerable<object[]> ExpectedFragments() => new[]
    {
        new object[] { "sqlserver", FilterOperators.IContains, "LOWER([t].[name]) LIKE LOWER('%' + @p0 + '%') ESCAPE '\\'" },
        new object[] { "sqlserver", FilterOperators.IStartsWith, "LOWER([t].[name]) LIKE LOWER(@p0 + '%') ESCAPE '\\'" },
        new object[] { "sqlserver", FilterOperators.IEndsWith, "LOWER([t].[name]) LIKE LOWER('%' + @p0) ESCAPE '\\'" },
        new object[] { "postgres", FilterOperators.IContains, "\"t\".\"name\" ILIKE '%' || @p0 || '%' ESCAPE '\\'" },
        new object[] { "postgres", FilterOperators.IStartsWith, "\"t\".\"name\" ILIKE @p0 || '%' ESCAPE '\\'" },
        new object[] { "postgres", FilterOperators.IEndsWith, "\"t\".\"name\" ILIKE '%' || @p0 ESCAPE '\\'" },
        new object[] { "mysql", FilterOperators.IContains, "LOWER(`t`.`name`) LIKE LOWER(CONCAT('%', @p0, '%')) ESCAPE '\\\\'" },
        new object[] { "mysql", FilterOperators.IStartsWith, "LOWER(`t`.`name`) LIKE LOWER(CONCAT(@p0, '%')) ESCAPE '\\\\'" },
        new object[] { "mysql", FilterOperators.IEndsWith, "LOWER(`t`.`name`) LIKE LOWER(CONCAT('%', @p0)) ESCAPE '\\\\'" },
        new object[] { "sqlite", FilterOperators.IContains, "LOWER(\"t\".\"name\") LIKE LOWER('%' || @p0 || '%') ESCAPE '\\'" },
        new object[] { "sqlite", FilterOperators.IStartsWith, "LOWER(\"t\".\"name\") LIKE LOWER(@p0 || '%') ESCAPE '\\'" },
        new object[] { "sqlite", FilterOperators.IEndsWith, "LOWER(\"t\".\"name\") LIKE LOWER('%' || @p0) ESCAPE '\\'" },
    };

    private static ISqlDialect Dialect(string name) => name switch
    {
        "sqlserver" => SqlServerDialect.Instance,
        "postgres" => PostgresDialect.Instance,
        "mysql" => MySqlDialect.Instance,
        "sqlite" => SqliteDialect.Instance,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(ExpectedFragments))]
    public void Fragment_IsTheDialectsCaseInsensitiveLike(string dialect, string op, string expected)
    {
        var parameters = new SqlParameterCollection();
        var result = TableFilter.GetSingleFilterParameterized(Dialect(dialect), parameters, "t", "name", op, "x");

        result.Sql.Should().Be(expected);
    }

    [Theory]
    [InlineData("sqlserver", "50\\%\\_\\[")]
    [InlineData("postgres", "50\\%\\_[")]
    [InlineData("mysql", "50\\%\\_[")]
    [InlineData("sqlite", "50\\%\\_[")]
    public void Value_IsEscapedLikeContains(string dialect, string expected)
    {
        var parameters = new SqlParameterCollection();
        var insensitive = TableFilter.GetSingleFilterParameterized(Dialect(dialect), parameters, "t", "name", FilterOperators.IContains, "50%_[");
        var sensitive = TableFilter.GetSingleFilterParameterized(Dialect(dialect), new SqlParameterCollection(), "t", "name", FilterOperators.Contains, "50%_[");

        insensitive.Parameters.Should().ContainSingle().Which.Value.Should().Be(expected);
        sensitive.Parameters.Single().Value.Should().Be(expected, "the case-insensitive family escapes exactly as _contains does");
    }

    [Theory]
    [InlineData("_icontains")]
    [InlineData("_istarts_with")]
    [InlineData("_iends_with")]
    public void SqlServerFragment_ParsesAsTSql(string op)
    {
        var result = TableFilter.GetSingleFilterParameterized(
            SqlServerDialect.Instance, new SqlParameterCollection(), "t", "name", op, "x");

        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader($"DECLARE @p0 nvarchar(10) = 'x'; SELECT 1 FROM [t] WHERE {result.Sql};");
        parser.Parse(reader, out var errors);
        errors.Should().BeEmpty(result.Sql);
    }

    /// <summary>
    /// UI-009: Postgres has no LIKE for a timestamp, uuid or enum; a pattern matches the text
    /// the read projection shows. A native text column stays bare (index-friendly), and a
    /// dialect without the cast leaves the column alone.
    /// </summary>
    [Theory]
    // A temporal column matches the ISO text a read returns (to_jsonb), others their output text.
    [InlineData("postgres", "timestamp without time zone", FilterOperators.Contains,
        "to_jsonb(\"t\".\"c\") #>> '{}' LIKE '%' || @p0 || '%' ESCAPE '\\'")]
    [InlineData("postgres", "uuid", FilterOperators.IContains,
        "CASE WHEN \"t\".\"c\" IS NULL THEN NULL ELSE format('%s', \"t\".\"c\") END ILIKE '%' || @p0 || '%' ESCAPE '\\'")]
    [InlineData("postgres", "date", FilterOperators.Like,
        "to_jsonb(\"t\".\"c\") #>> '{}' LIKE @p0")]
    [InlineData("postgres", "text", FilterOperators.Contains, "\"t\".\"c\" LIKE '%' || @p0 || '%' ESCAPE '\\'")]
    [InlineData("postgres", "character varying", FilterOperators.Contains, "\"t\".\"c\" LIKE '%' || @p0 || '%' ESCAPE '\\'")]
    [InlineData("sqlserver", "datetime2", FilterOperators.Contains, "[t].[c] LIKE '%' + @p0 + '%' ESCAPE '\\'")]
    public void Pattern_OnAColumnReadAsText_MatchesThatText(string dialect, string columnType, string op, string expected)
    {
        var result = TableFilter.GetSingleFilterParameterized(
            Dialect(dialect), new SqlParameterCollection(), "t", "c", op, "2026", columnType);

        result.Sql.Should().Be(expected);
    }

    [Fact]
    public void Operators_AreColumnOperators()
    {
        FilterOperators.ColumnOperators.Should().Contain(new[]
        {
            FilterOperators.IContains, FilterOperators.IStartsWith, FilterOperators.IEndsWith,
        });
    }

    /// <summary>
    /// The LOWER() default matches regardless of the engine's own LIKE case rule. SQLite's LIKE
    /// ignores ASCII case by default, so the pragma makes it case-sensitive (like PostgreSQL's
    /// LIKE or a <c>_CS_</c> SQL Server collation); <c>_contains</c> is the control that the
    /// fixture really is case-sensitive.
    /// </summary>
    [Theory]
    [InlineData(FilterOperators.IContains, "MiTh", true)]
    [InlineData(FilterOperators.IStartsWith, "sMI", true)]
    [InlineData(FilterOperators.IEndsWith, "ITH", true)]
    [InlineData(FilterOperators.IContains, "%", false)]
    [InlineData(FilterOperators.IContains, "_", false)]
    [InlineData(FilterOperators.Contains, "smith", false)]
    [InlineData(FilterOperators.Contains, "Smith", true)]
    public async Task Sqlite_CaseSensitiveLike_MatchesIgnoringCase(string op, string value, bool matches)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using (var setup = conn.CreateCommand())
        {
            setup.CommandText = "PRAGMA case_sensitive_like = ON; CREATE TABLE t (name TEXT); INSERT INTO t VALUES ('Smith');";
            await setup.ExecuteNonQueryAsync();
        }

        var result = TableFilter.GetSingleFilterParameterized(
            SqliteDialect.Instance, new SqlParameterCollection(), "t", "name", op, value);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM t WHERE {result.Sql}";
        foreach (var p in result.Parameters)
            cmd.Parameters.AddWithValue(p.Name, p.Value);

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        count.Should().Be(matches ? 1 : 0);
    }
}
