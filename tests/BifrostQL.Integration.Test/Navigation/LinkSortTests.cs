using BifrostQL.Core.QueryModel;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.Navigation;

/// <summary>
/// Sorting by a to-one relationship's column (<c>&lt;link&gt;__Name_desc</c> on Products sorts by
/// the category's name) on each real engine: the root row window, and the per-parent paged
/// collection whose window order is a <c>ROW_NUMBER() OVER (… ORDER BY …)</c>.
/// </summary>
public abstract class LinkSortTestBase<TDatabase> : IClassFixture<DatabaseFixture<TDatabase>>
    where TDatabase : IIntegrationTestDatabase, new()
{
    protected readonly DatabaseFixture<TDatabase> Fixture;

    protected LinkSortTestBase(DatabaseFixture<TDatabase> fixture) => Fixture = fixture;

    private GqlObjectQuery Query(string tableName, params string[] sort)
    {
        var table = Fixture.Database.DbModel.GetTableFromDbName(tableName);
        return new GqlObjectQuery
        {
            DbTable = table,
            TableName = tableName,
            GraphQlName = tableName,
            SchemaName = table.TableSchema,
            Limit = -1,
            Sort = sort.ToList(),
            ScalarColumns = table.Columns.Select(c => new GqlObjectColumn(c.ColumnName)).ToList(),
        };
    }

    private string CategoryNameToken()
    {
        var products = Fixture.Database.DbModel.GetTableFromDbName("Products");
        return LinkSortColumns.For(products)
            .Single(t => t.Link.ParentTable.DbName == "Categories" && t.Column.ColumnName == "Name").Name;
    }

    [SkippableFact]
    public void RootRows_SortByParentColumn_ThenOwnColumn()
    {
        Fixture.EnsureAvailable();
        var query = Query("Products", $"{CategoryNameToken()}_desc", "Name_asc");
        query.Limit = 8;

        var result = QueryExecutor.Execute(query, Fixture.Database.DbModel, Fixture.Database.ConnFactory)["Products"];
        var names = result.data.Select(r => r[result.index["Name"]]?.ToString()).ToList();

        // Sports, then Home & Garden (category names descending), each by product name.
        names.Should().Equal(
            "Basketball", "Dumbbells", "Tennis Racket", "Yoga Mat",
            "Fertilizer", "Garden Hose", "Lawn Mower", "Plant Pot");
    }

    [SkippableFact]
    public void PagedCollection_WindowOrdersByParentColumn()
    {
        Fixture.EnsureAvailable();
        var categories = Query("Categories", "Id_asc");
        var products = Query("Products", $"{CategoryNameToken()}_asc", "Name_desc");
        products.GraphQlName = "products";
        products.IncludeResult = true;
        products.Limit = 2;
        categories.Links.Add(products);
        categories.ConnectLinks(Fixture.Database.DbModel);

        var results = QueryExecutor.Execute(categories, Fixture.Database.DbModel, Fixture.Database.ConnFactory);
        var page = results[categories.Joins.Single().JoinName];
        var books = page.data
            .Where(r => Convert.ToInt64(r[page.index["src_id"]]) == 2)
            .Select(r => r[page.index["Name"]]?.ToString())
            .ToList();

        // Every product of one category shares the category name, so the own-column sort decides.
        books.Should().Equal("The Pragmatic Programmer", "Design Patterns");
    }
}

public sealed class SqliteLinkSortTests : LinkSortTestBase<SqliteTestDatabase>
{
    public SqliteLinkSortTests(DatabaseFixture<SqliteTestDatabase> fixture) : base(fixture) { }
}

public sealed class SqlServerLinkSortTests : LinkSortTestBase<SqlServerTestDatabase>
{
    public SqlServerLinkSortTests(DatabaseFixture<SqlServerTestDatabase> fixture) : base(fixture) { }
}

public sealed class MySqlLinkSortTests : LinkSortTestBase<MySqlTestDatabase>
{
    public MySqlLinkSortTests(DatabaseFixture<MySqlTestDatabase> fixture) : base(fixture) { }
}

public sealed class PostgresLinkSortTests : LinkSortTestBase<PostgresTestDatabase>
{
    public PostgresLinkSortTests(DatabaseFixture<PostgresTestDatabase> fixture) : base(fixture) { }
}
