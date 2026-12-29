using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.MySql;
using FluentAssertions;
using GraphQL;
using MySqlConnector;

namespace BifrostQL.Integration.Test;

/// <summary>
/// MySQL's <c>utf8mb4_general_ci</c> (MariaDB's default before 11.5) and <c>utf8mb4_unicode_ci</c>
/// give every supplementary character one weight: <c>'😀' = '🚀'</c>, so <c>_icontains: "😀"</c>
/// found the rows holding 🚀 and <c>_eq: "a😀"</c> matched <c>a🚀</c>. Text holding one now
/// compares under <c>utf8mb4_unicode_520_ci</c> (same case and accent insensitivity), and a
/// language variant (<c>utf8mb4_german2_ci</c>) keeps its collation and requires the character.
/// </summary>
public sealed class MySqlSupplementaryTextFilterTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private TestDatabase? _db;
    private PathCache<Inputs> _pathCache = null!;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql)) return;
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "supplementary text");
        await _db.ExecuteAsync(
            "CREATE TABLE notes (id INT PRIMARY KEY, " +
            "general VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NULL, " +
            "unicode VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL, " +
            "german VARCHAR(50) CHARACTER SET utf8mb4 COLLATE utf8mb4_german2_ci NULL)");
        await _db.ExecuteAsync(
            "INSERT INTO notes VALUES (1, 'a😀', 'a😀', 'a😀'), (2, 'a🚀', 'a🚀', 'a🚀'), (3, 'A😀 x', 'A😀 x', 'A😀 x'), (4, 'plain', 'plain', 'plain')");

        var connFactory = new MySqlDbConnFactory(_db.ConnectionString);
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
        {
            MySqlConnection.ClearAllPools();
            await _db.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("general")]
    [InlineData("unicode")]
    [InlineData("german")]
    public async Task AnEmoji_MatchesOnlyItself_AndCaseStaysInsensitive(string column)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        var model = (IDbModel)(await _pathCache.GetValueAsync(EndpointPath))["model"]!;
        model.GetTableFromDbName("notes").ColumnLookup[column].Collation.Should().StartWith("utf8mb4_", "the schema reader reads it");

        (await IdsAsync(column, "_icontains", "😀")).Should().Equal(1, 3);
        (await IdsAsync(column, "_icontains", "A😀")).Should().Equal(1, 3);
        (await IdsAsync(column, "_eq", "a😀")).Should().Equal(1);
        (await IdsAsync(column, "_neq", "a😀")).Should().Equal(2, 3, 4);
        (await IdsAsync(column, "_in", new List<object?> { "a🚀", "plain" })).Should().Equal(2, 4);
        (await IdsAsync(column, "_icontains", "plain")).Should().Equal(new[] { 4 }, "control");
    }

    private async Task<List<int>> IdsAsync(string column, string op, object value)
    {
        var model = (IDbModel)(await _pathCache.GetValueAsync(EndpointPath))["model"]!;
        var table = model.GetTableFromDbName("notes");
        var query = new GqlObjectQuery
        {
            DbTable = table,
            SchemaName = table.TableSchema,
            TableName = table.DbName,
            GraphQlName = table.GraphQlName,
            Path = table.GraphQlName,
            Filter = TableFilter.FromObject(
                new Dictionary<string, object?> { [column] = new Dictionary<string, object?> { [op] = value } }, table),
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
