using BifrostQL.Core.QueryModel;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.Navigation;

/// <summary>
/// A sort that names one column twice (<c>[Name_asc, Name_desc]</c>) orders by its FIRST
/// token on every engine: the later token for the same column is dropped, as it could only
/// break ties the first already broke. SQL Server refused the repeated column outright
/// (error 169, "A column has been specified more than once in the order by list") while
/// SQLite, PostgreSQL and MySQL ignored the repeat, so one query answered on three engines
/// and failed on the fourth. Each fact compares against the single-token query on the same
/// engine: root window, primary-key column (which the key tie-break also orders by), and
/// the per-parent paged window.
/// </summary>
public abstract class DuplicateSortTestBase<TDatabase> : IClassFixture<DatabaseFixture<TDatabase>>
    where TDatabase : IIntegrationTestDatabase, new()
{
    protected readonly DatabaseFixture<TDatabase> Fixture;

    protected DuplicateSortTestBase(DatabaseFixture<TDatabase> fixture) => Fixture = fixture;

    private GqlObjectQuery Query(string tableName, params string[] sort)
    {
        var table = Fixture.Database.DbModel.GetTableFromDbName(tableName);
        return new GqlObjectQuery
        {
            DbTable = table,
            TableName = tableName,
            GraphQlName = tableName,
            SchemaName = table.TableSchema,
            Limit = 5,
            Sort = sort.ToList(),
            ScalarColumns = table.Columns.Select(c => new GqlObjectColumn(c.ColumnName)).ToList(),
        };
    }

    private List<string?> RootNames(params string[] sort)
    {
        var result = QueryExecutor.Execute(Query("Products", sort), Fixture.Database.DbModel, Fixture.Database.ConnFactory)["Products"];
        return result.data.Select(r => r[result.index["Name"]]?.ToString()).ToList();
    }

    [SkippableFact]
    public void RootRows_RepeatedColumn_OrdersByTheFirstToken()
    {
        Fixture.EnsureAvailable();
        var control = RootNames("Name_desc");
        control.Should().HaveCount(5);

        RootNames("Name_desc", "Name_asc").Should().Equal(control);
    }

    [SkippableFact]
    public void RootRows_RepeatedKeyColumn_OrdersByTheFirstToken()
    {
        Fixture.EnsureAvailable();
        var control = RootNames("Id_desc");
        control.Should().HaveCount(5);

        RootNames("Id_desc", "Id_asc").Should().Equal(control);
    }

    private List<string?> PagedBookNames(params string[] sort)
    {
        var categories = Query("Categories", "Id_asc");
        categories.Limit = -1;
        var products = Query("Products", sort);
        products.GraphQlName = "products";
        products.IncludeResult = true;
        products.Limit = 2;
        categories.Links.Add(products);
        categories.ConnectLinks(Fixture.Database.DbModel);

        var results = QueryExecutor.Execute(categories, Fixture.Database.DbModel, Fixture.Database.ConnFactory);
        var page = results[categories.Joins.Single().JoinName];
        return page.data
            .Where(r => Convert.ToInt64(r[page.index["src_id"]]) == 2)
            .Select(r => r[page.index["Name"]]?.ToString())
            .ToList();
    }

    [SkippableFact]
    public void PagedCollection_RepeatedColumn_OrdersByTheFirstToken()
    {
        Fixture.EnsureAvailable();
        var control = PagedBookNames("Name_desc");
        control.Should().HaveCount(2);

        PagedBookNames("Name_desc", "Name_asc").Should().Equal(control);
    }
}

public sealed class SqliteDuplicateSortTests : DuplicateSortTestBase<SqliteTestDatabase>
{
    public SqliteDuplicateSortTests(DatabaseFixture<SqliteTestDatabase> fixture) : base(fixture) { }
}

public sealed class SqlServerDuplicateSortTests : DuplicateSortTestBase<SqlServerTestDatabase>
{
    public SqlServerDuplicateSortTests(DatabaseFixture<SqlServerTestDatabase> fixture) : base(fixture) { }
}

public sealed class MySqlDuplicateSortTests : DuplicateSortTestBase<MySqlTestDatabase>
{
    public MySqlDuplicateSortTests(DatabaseFixture<MySqlTestDatabase> fixture) : base(fixture) { }
}

public sealed class PostgresDuplicateSortTests : DuplicateSortTestBase<PostgresTestDatabase>
{
    public PostgresDuplicateSortTests(DatabaseFixture<PostgresTestDatabase> fixture) : base(fixture) { }
}
