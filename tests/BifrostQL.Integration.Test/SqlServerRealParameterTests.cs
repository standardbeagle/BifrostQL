using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using FluentAssertions;
using GraphQL;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A SQL Server <c>real</c> holds a single-precision float, and every read returns its shortest
/// text (1.17549435E-38f reads as 1.1754944E-38). A client filters with that text, which arrives
/// as a double. SqlClient binds a double as float(53), so SQL Server widens the column to compare,
/// and the stored real (1.1754943508222875E-38 as a double) is not the double 1.1754944E-38:
/// <c>_eq</c> and <c>_in</c> found nothing.
/// </summary>
public sealed class SqlServerRealParameterTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const double ReadBack = 1.1754944E-38;
    private static string? Master => TestDatabases.MasterConnectionString(TestEngine.SqlServer);

    private TestDatabase? _db;
    private PathCache<Inputs> _pathCache = null!;

    public async ValueTask InitializeAsync()
    {
        if (Master is null) return;
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "real_param");
        var connFactory = new BifrostQL.SqlServer.SqlServerDbConnFactory(_db.ConnectionString);

        await using (var conn = connFactory.GetConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE measures (id INT PRIMARY KEY, r REAL NULL); " +
                "INSERT INTO measures (id, r) VALUES (1, CAST(1.17549435E-38 AS real)), (2, CAST(1.5 AS real)), (3, CAST(-3.4028235E+38 AS real))";
            await cmd.ExecuteNonQueryAsync();
        }

        var model = await new DbModelLoader(connFactory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        _pathCache = new PathCache<Inputs>();
        _pathCache.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["dbSchema"] = DbSchema.FromModel(model),
            ["connFactory"] = connFactory,
        })));
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Fact]
    public async Task EqFilter_WithTheShortestTextOfTheStoredReal_FindsTheRow()
    {
        Assert.SkipUnless(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsWhereAsync("_eq", ReadBack)).Should().Equal(1);
    }

    [Fact]
    public async Task InFilter_WithTheShortestTextOfEachStoredReal_FindsEveryRow()
    {
        Assert.SkipUnless(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsWhereAsync("_in", new List<object?> { -3.4028235E+38, ReadBack })).Should().Equal(1, 3);
    }

    [Fact]
    public async Task EqFilter_WithAValueNoRealHolds_FindsNothing()
    {
        Assert.SkipUnless(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        // Control: the narrowing compares at the column's precision, it does not match loosely.
        (await IdsWhereAsync("_eq", 1.25)).Should().BeEmpty();
        (await IdsWhereAsync("_eq", 1.5)).Should().Equal(2);
    }

    private async Task<List<int>> IdsWhereAsync(string op, object value)
    {
        var model = (IDbModel)(await _pathCache.GetValueAsync(EndpointPath))["model"]!;
        var table = model.GetTableFromDbName("measures");
        var query = new GqlObjectQuery
        {
            DbTable = table,
            SchemaName = table.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
            Filter = TableFilter.FromObject(
                new Dictionary<string, object?> { ["r"] = new Dictionary<string, object?> { [op] = value } }, table),
        };
        query.ScalarColumns.Add(new GqlObjectColumn("id"));
        var reader = new QueryIntentExecutor(_pathCache, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = Array.Empty<IFilterTransformer>(),
        }));
        var result = await reader.ExecuteAsync(new QueryIntent { Query = query, Endpoint = EndpointPath });
        return result.Rows.Select(r => Convert.ToInt32(r["id"])).OrderBy(x => x).ToList();
    }
}
