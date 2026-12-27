using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test;

/// <summary>
/// SQLite has no datetime storage: a <c>DATETIME</c> column holds whatever text its writer chose,
/// and SQLite compares that text. A GraphQL write stored the client's seven-digit spelling
/// (<c>0001-01-01T00:00:00.0000000</c>), which the trimmed spelling an OData literal or RESP key
/// carries (<c>0001-01-01T00:00:00</c>) did not equal; a typed filter bound Microsoft.Data.Sqlite's
/// spelling (<c>2024-03-10 02:30:00.1</c>), so equality found nothing and ranges ordered by
/// spelling, not by instant. Text now has its fraction trimmed on both sides (writes included),
/// and a typed instant compares both sides in one canonical text.
/// </summary>
public sealed class SqliteDateTimeTextTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bifrost-sqlite-dt-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_path};Pooling=False";
    private PathCache<Inputs> _pathCache = null!;

    public async ValueTask InitializeAsync()
    {
        // Rows 1-3 were written by other tools, each in its own spelling of an instant:
        // Microsoft.Data.Sqlite / datetime('now') (space), an ISO writer (T, padded fraction).
        await ExecAsync("""
            CREATE TABLE events (id INT PRIMARY KEY, at DATETIME NULL);
            INSERT INTO events (id, at) VALUES (1, '1970-01-01 00:00:00'), (2, '1970-01-01T00:00:00.0000000'), (3, '2024-03-10 02:30:00.1');
            """);
        var connFactory = new SqliteDbConnFactory(ConnectionString);
        var model = await new DbModelLoader(connFactory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        _pathCache = new PathCache<Inputs>();
        _pathCache.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["dbSchema"] = DbSchema.FromModel(model),
            ["connFactory"] = connFactory,
        })));
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Insert_StoresTheTextWithItsFractionTrimmed()
    {
        await InsertAsync(10, "2024-03-10T02:30:00.1000000");
        await InsertAsync(11, "0001-01-01 00:00:00.0000000");
        await InsertAsync(12, "9999-12-31T23:59:59.9999999");
        await InsertAsync(13, new DateTime(2024, 3, 10, 2, 30, 0).AddTicks(1));
        await InsertAsync(14, "2024-03-10");
        await InsertAsync(15, "2024-03-10T02:30:00+01:00");

        (await StoredAsync(10)).Should().Be("2024-03-10T02:30:00.1");
        (await StoredAsync(11)).Should().Be("0001-01-01 00:00:00", "the separator is the client's");
        (await StoredAsync(12)).Should().Be("9999-12-31T23:59:59.9999999");
        (await StoredAsync(13)).Should().Be("2024-03-10 02:30:00.0000001", "a typed DateTime is Microsoft.Data.Sqlite's spelling");
        (await StoredAsync(14)).Should().Be("2024-03-10", "a date alone has no fraction to trim");
        (await StoredAsync(15)).Should().Be("2024-03-10T02:30:00+01:00", "text with a zone is stored as sent");
    }

    [Fact]
    public async Task EqFilter_WithATypedInstant_FindsTheRowAGraphQlWriteStored()
    {
        await InsertAsync(10, "2024-03-10T02:30:00.0000001");

        (await IdsWhereAsync("_eq", new DateTime(2024, 3, 10, 2, 30, 0).AddTicks(1))).Should().Equal(10);
    }

    [Fact]
    public async Task EqFilter_WithATypedInstant_FindsEveryRowNamingIt_InAnySpelling()
    {
        (await IdsWhereAsync("_eq", new DateTime(1970, 1, 1))).Should().Equal(1, 2);
        (await IdsWhereAsync("_in", new List<object?> { new DateTime(1970, 1, 1), new DateTime(2024, 3, 10, 2, 30, 0, 100) })).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task RangeFilter_WithATypedInstant_OrdersByInstant_NotBySpelling()
    {
        // As text, '1970-01-01T00:00:00.0000000' sorts after '1970-01-01 00:00:00'.
        (await IdsWhereAsync("_gt", new DateTime(1970, 1, 1))).Should().Equal(3);
        (await IdsWhereAsync("_lte", new DateTime(1970, 1, 1))).Should().Equal(1, 2);
    }

    [Fact]
    public async Task TextFilter_MatchesThePaddedAndTrimmedFraction_ButKeepsTheSeparator()
    {
        await InsertAsync(10, "0001-01-01T00:00:00.0000000");

        // Text (a GraphQL or OData literal, a RESP key segment) names a spelling, padded or not:
        // the trimmed spelling an OData literal or RESP key carries and the padded one a client
        // echoes both find the row a padded write stored...
        (await IdsWhereAsync("_eq", "0001-01-01T00:00:00")).Should().Equal(10);
        (await IdsWhereAsync("_eq", "0001-01-01T00:00:00.0000000")).Should().Equal(10);
        // ...a padded row another tool wrote included...
        (await IdsWhereAsync("_eq", "1970-01-01T00:00:00")).Should().Equal(2);
        // ...and the other separator names only the row that holds it (RESP keeps one key per row).
        (await IdsWhereAsync("_eq", "1970-01-01 00:00:00")).Should().Equal(1);
    }

    private async Task InsertAsync(int id, object at)
    {
        var writer = new MutationIntentExecutor(_pathCache, new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() });
        var result = await writer.ExecuteAsync(new MutationIntent
        {
            Table = "main.events",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["id"] = id, ["at"] = at },
            Endpoint = EndpointPath,
        });
        result.AffectedRows.Should().Be(1);
    }

    private async Task<string?> StoredAsync(int id)
    {
        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT at FROM events WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    private async Task<List<int>> IdsWhereAsync(string op, object value)
    {
        var model = (IDbModel)(await _pathCache.GetValueAsync(EndpointPath))["model"]!;
        var table = model.GetTableFromDbName("events");
        var query = new GqlObjectQuery
        {
            DbTable = table,
            SchemaName = table.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
            Filter = TableFilter.FromObject(
                new Dictionary<string, object?> { ["at"] = new Dictionary<string, object?> { [op] = value } }, table),
        };
        query.ScalarColumns.Add(new GqlObjectColumn("id"));
        var reader = new QueryIntentExecutor(_pathCache, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = Array.Empty<IFilterTransformer>(),
        }));
        var result = await reader.ExecuteAsync(new QueryIntent { Query = query, Endpoint = EndpointPath });
        return result.Rows.Select(r => Convert.ToInt32(r["id"])).OrderBy(x => x).ToList();
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
