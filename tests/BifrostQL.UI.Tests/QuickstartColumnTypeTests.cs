using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// R1-05: the SQLite quick starts declared their timestamps TEXT and their flags INTEGER, so the
/// grid showed raw <c>2024-01-10 10:00:00</c> and <c>1</c> where every other engine shows a date
/// and a tick. SQLite keeps the declared type name, and the server reads DATETIME / DATE /
/// BOOLEAN columns as date-times and booleans, so the schemas declare them.
/// </summary>
public sealed class QuickstartColumnTypeTests
{
    // Membership Manager mirrors a PostgreSQL schema and a hosted sample whose documents type
    // these columns as String; SQLite Advanced shows SQLite's own idioms on purpose.
    private static readonly HashSet<string> Untyped = new(StringComparer.Ordinal) { "membership-manager", "sqlite-advanced" };

    private static readonly Regex UntypedColumn = new(
        @"^\s+(?<name>(?:is|has)_[a-z_]+)\s+INTEGER\b|^\s+(?<name>[a-z_]+_at|[a-z_]*_?date)\s+TEXT\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static IEnumerable<object[]> Schemas() =>
        QuickstartSchemas.SchemaNames.Where(n => !Untyped.Contains(n)).Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Schemas))]
    public async Task Dates_and_flags_are_declared_as_dates_and_booleans(string schema)
    {
        var sql = await QuickstartSchemas.LoadSchemaSql(schema);
        sql.Should().NotBeNull();
        UntypedColumn.Matches(sql!).Select(m => m.Groups["name"].Value)
            .Should().BeEmpty("a TEXT timestamp or INTEGER flag reads raw in the grid");
    }

    [Fact]
    public async Task The_scan_finds_untyped_columns_where_they_are_kept()
    {
        // Control: the pattern matches the shapes it refuses.
        var sql = await QuickstartSchemas.LoadSchemaSql("membership-manager");
        UntypedColumn.Matches(sql!).Select(m => m.Groups["name"].Value)
            .Should().Contain(new[] { "is_active", "created_at", "start_date" });
    }
}
