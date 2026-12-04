using BifrostQL.Core.QueryModel;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.Navigation;

/// <summary>
/// <c>_icontains</c> / <c>_istarts_with</c> / <c>_iends_with</c> against each real engine.
/// The seeded product names are mixed case ("Laptop", "Tablet", "Headphones"); every search
/// value below has a different case from the stored text.
/// </summary>
public abstract class CaseInsensitiveFilterTestBase<TDatabase> : IClassFixture<DatabaseFixture<TDatabase>>
    where TDatabase : IIntegrationTestDatabase, new()
{
    protected readonly DatabaseFixture<TDatabase> Fixture;

    protected CaseInsensitiveFilterTestBase(DatabaseFixture<TDatabase> fixture) => Fixture = fixture;

    protected List<string> Names(string op, string value)
    {
        Fixture.EnsureAvailable();
        var table = Fixture.Database.DbModel.GetTableFromDbName("Products");
        var query = new GqlObjectQuery
        {
            DbTable = table,
            TableName = "Products",
            GraphQlName = "Products",
            SchemaName = table.TableSchema,
            Limit = -1,
            Sort = new List<string> { "Id_asc" },
            ScalarColumns = table.Columns.Select(c => new GqlObjectColumn(c.ColumnName)).ToList(),
            Filter = TableFilter.FromObject(new Dictionary<string, object?>
            {
                ["Name"] = new Dictionary<string, object?> { [op] = value },
            }, table),
        };
        var results = QueryExecutor.Execute(query, Fixture.Database.DbModel, Fixture.Database.ConnFactory);
        var nameIndex = results["Products"].index["Name"];
        return results["Products"].data.Select(r => r[nameIndex]?.ToString() ?? "").ToList();
    }

    [SkippableFact]
    public void IContains_MatchesOtherCase() => Names(FilterOperators.IContains, "LAPTOP").Should().Equal("Laptop");

    [SkippableFact]
    public void IStartsWith_MatchesOtherCase() => Names(FilterOperators.IStartsWith, "tAB").Should().Equal("Tablet");

    [SkippableFact]
    public void IEndsWith_MatchesOtherCase() => Names(FilterOperators.IEndsWith, "PHONES").Should().Equal("Headphones");

    [SkippableFact]
    public void IContains_EscapesWildcards()
    {
        Names(FilterOperators.IContains, "%").Should().BeEmpty("a bare % is matched literally, not as a wildcard");
        Names(FilterOperators.IContains, "_").Should().BeEmpty();
    }
}

public sealed class SqliteCaseInsensitiveFilterTests : CaseInsensitiveFilterTestBase<SqliteTestDatabase>
{
    public SqliteCaseInsensitiveFilterTests(DatabaseFixture<SqliteTestDatabase> fixture) : base(fixture) { }
}

public sealed class SqlServerCaseInsensitiveFilterTests : CaseInsensitiveFilterTestBase<SqlServerTestDatabase>
{
    public SqlServerCaseInsensitiveFilterTests(DatabaseFixture<SqlServerTestDatabase> fixture) : base(fixture) { }
}

public sealed class MySqlCaseInsensitiveFilterTests : CaseInsensitiveFilterTestBase<MySqlTestDatabase>
{
    public MySqlCaseInsensitiveFilterTests(DatabaseFixture<MySqlTestDatabase> fixture) : base(fixture) { }
}

public sealed class PostgresCaseInsensitiveFilterTests : CaseInsensitiveFilterTestBase<PostgresTestDatabase>
{
    public PostgresCaseInsensitiveFilterTests(DatabaseFixture<PostgresTestDatabase> fixture) : base(fixture) { }

    /// <summary>The gap these operators close: PostgreSQL's LIKE on text is case-sensitive.</summary>
    [SkippableFact]
    public void Contains_IsCaseSensitive_OnPostgres() => Names(FilterOperators.Contains, "laptop").Should().BeEmpty();
}
