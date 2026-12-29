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
/// SQLite has no boolean storage: a <c>BOOLEAN</c> column holds the integers 0 and 1, and the
/// reader hands back a <see cref="long"/>. GraphQL's Boolean scalar turned it into
/// <c>false</c>/<c>true</c>, but the protocol adapters (OData, MCP, RESP, LDAP, feeds) read
/// rows through the query intent and serialized the number. The intent now returns a Boolean
/// column's value as a <see cref="bool"/>, so every JSON door writes <c>true</c>/<c>false</c>.
/// </summary>
public sealed class SqliteBooleanIntentRowTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bifrost-sqlite-bool-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_path};Pooling=False";
    private PathCache<Inputs> _pathCache = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new SqliteConnection(ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE owners (id INT PRIMARY KEY, active BOOLEAN NOT NULL);
                INSERT INTO owners (id, active) VALUES (1, 1), (2, 0);
                CREATE TABLE things (id INT PRIMARY KEY, flag BOOLEAN NULL, n INT NULL, owner_id INT NULL REFERENCES owners (id));
                INSERT INTO things (id, flag, n, owner_id) VALUES (1, 1, 1, 2), (2, 0, 0, 1), (3, NULL, NULL, NULL), (4, 2, 2, NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }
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
    public async Task ABooleanColumn_ReadsAsBool_AndAnIntegerColumnStaysANumber()
    {
        var rows = await ReadAsync(query => { });

        // A 2 is not a flag: it stays the number it is, not true.
        rows.Select(r => r["flag"]).Should().Equal(true, false, null, 2L);
        rows.Select(r => r["flag"]?.GetType()).Should().Equal(typeof(bool), typeof(bool), null, typeof(long));
        // Control: the same 0/1 in an INT column is a number, not a boolean.
        rows.Select(r => r["n"]).Should().Equal(1L, 0L, null, 2L);
    }

    [Fact]
    public async Task ABooleanColumnOfALinkedTable_ReadsAsBool()
    {
        var rows = await ReadAsync(query =>
        {
            var owners = query.DbTable.SingleLinks.Single();
            var link = new GqlObjectQuery
            {
                DbTable = owners.Value.ParentTable,
                SchemaName = owners.Value.ParentTable.TableSchema,
                TableName = owners.Value.ParentTable.DbName,
                GraphQlName = owners.Key,
                FieldName = owners.Key,
            };
            link.ScalarColumns.Add(new GqlObjectColumn("active"));
            query.Links.Add(link);
        });

        rows.Select(r => r.TryGetValue("owners.active", out var v) ? v : "absent").Should().Equal(false, true, "absent", "absent");
    }

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadAsync(Action<GqlObjectQuery> shape)
    {
        var model = (IDbModel)(await _pathCache.GetValueAsync(EndpointPath))["model"]!;
        var table = model.GetTableFromDbName("things");
        var query = new GqlObjectQuery
        {
            DbTable = table,
            SchemaName = table.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
        };
        foreach (var column in new[] { "id", "flag", "n", "owner_id" })
            query.ScalarColumns.Add(new GqlObjectColumn(column));
        query.Sort.Add("id_asc");
        shape(query);
        var reader = new QueryIntentExecutor(_pathCache, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = Array.Empty<IFilterTransformer>(),
        }));
        var result = await reader.ExecuteAsync(new QueryIntent { Query = query, Endpoint = EndpointPath });
        return result.Rows;
    }
}
