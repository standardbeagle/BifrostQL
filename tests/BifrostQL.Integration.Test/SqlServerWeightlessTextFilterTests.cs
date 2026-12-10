using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.SqlServer;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.SqlClient;

namespace BifrostQL.Integration.Test;

/// <summary>
/// SQL Server's default collation (<c>SQL_Latin1_General_CP1_CI_AS</c>) gives emoji and 19,181
/// BMP code points no weight: <c>N'a😀b' = N'ab'</c> is true, so <c>_icontains: "😀"</c> matched
/// every row and <c>_eq: "ab😀"</c> matched <c>ab</c>. A text filter whose text holds such a
/// character compares under the column's <c>_100_…_SC</c> collation with the same sensitivity,
/// and a character that collation also ignores (✨) must occur as given. Rows are seeded with and
/// without the characters; every column but <c>body_cs</c>/<c>body100</c>/<c>vbody</c> is on the
/// database default.
/// </summary>
public sealed class SqlServerWeightlessTextFilterTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private static string? Master => TestDatabases.MasterConnectionString(TestEngine.SqlServer);

    private TestDatabase? _db;
    private PathCache<Inputs> _pathCache = null!;

    // id → body. Every text column but vbody holds the same text.
    private static readonly (int Id, string? Body)[] Rows =
    {
        (1, "abc😀"), (2, "abc"), (3, "ABC😀 x"), (4, "plain"), (5, "a😀b"),
        (6, "x🚀"), (7, "sparkle ✨"), (8, "ab"), (9, null),
    };

    private static readonly int[] NonNull = Rows.Where(r => r.Body is not null).Select(r => r.Id).ToArray();

    public async Task InitializeAsync()
    {
        if (Master is null) return;
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "weightless_text");
        await using (var conn = new SqlConnection(_db.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "CREATE TABLE notes (id INT PRIMARY KEY, body NVARCHAR(100) NULL, " +
                "body_cs NVARCHAR(100) COLLATE Latin1_General_CS_AS NULL, " +
                "body100 NVARCHAR(100) COLLATE Latin1_General_100_CI_AS NULL, vbody VARCHAR(100) NULL); " +
                "CREATE TABLE tags (code NVARCHAR(20) NOT NULL PRIMARY KEY, label NVARCHAR(20) NOT NULL); " +
                "INSERT INTO tags (code, label) VALUES (N'k', N'one');";
            await cmd.ExecuteNonQueryAsync();
            foreach (var (id, body) in Rows)
            {
                await using var insert = conn.CreateCommand();
                insert.CommandText = "INSERT INTO notes (id, body, body_cs, body100, vbody) VALUES (@id, @b, @b, @b, @b)";
                insert.Parameters.AddWithValue("@id", id);
                insert.Parameters.AddWithValue("@b", (object?)body ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync();
            }
        }

        var connFactory = new SqlServerDbConnFactory(_db.ConnectionString);
        var model = await new DbModelLoader(connFactory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        _pathCache = new PathCache<Inputs>();
        _pathCache.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["dbSchema"] = DbSchema.FromModel(model),
            ["connFactory"] = connFactory,
        })));
    }

    public async Task DisposeAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }

    private static int[] Where(Func<string, bool> holds) => Rows.Where(r => r.Body is not null && holds(r.Body)).Select(r => r.Id).ToArray();

    [SkippableFact]
    public async Task SchemaReader_ReadsTheColumnCollation()
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");
        var model = (IDbModel)(await _pathCache.GetValueAsync(EndpointPath))["model"]!;
        var notes = model.GetTableFromDbName("notes");

        notes.ColumnLookup["body"].Collation.Should().Be("SQL_Latin1_General_CP1_CI_AS");
        notes.ColumnLookup["body_cs"].Collation.Should().Be("Latin1_General_CS_AS");
        notes.ColumnLookup["id"].Collation.Should().BeNull("an int has no collation");
    }

    [SkippableTheory]
    [InlineData("_icontains", "😀")]
    [InlineData("_contains", "😀")]
    [InlineData("_like", "%😀%")]
    public async Task Contains_AnEmoji_FindsOnlyTheRowsHoldingIt(string op, string pattern)
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsAsync("body", op, pattern)).Should().Equal(1, 3, 5);
        (await IdsAsync("body", "_icontains", "🚀")).Should().Equal(6);
    }

    [SkippableFact]
    public async Task Icontains_KeepsCaseInsensitivityForTheRestOfThePattern()
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsAsync("body", "_icontains", "ABC😀")).Should().Equal(1, 3);
        (await IdsAsync("body", "_icontains", "abc😀")).Should().Equal(1, 3);
        (await IdsAsync("body", "_starts_with", "aBc😀")).Should().Equal(new[] { 1, 3 }, "the column is case-insensitive");
        (await IdsAsync("body", "_eq", "ABC😀 X")).Should().Equal(3);
    }

    [SkippableFact]
    public async Task CaseSensitiveColumn_StaysCaseSensitive()
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsAsync("body_cs", "_contains", "ABC😀")).Should().Equal(3);
        (await IdsAsync("body_cs", "_contains", "😀")).Should().Equal(1, 3, 5);
    }

    [SkippableFact]
    public async Task Eq_WithAnEmoji_DoesNotMatchTheTextWithoutIt()
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsAsync("body", "_eq", "ab😀")).Should().BeEmpty();
        (await IdsAsync("body", "_eq", "abc😀")).Should().Equal(1);
        (await IdsAsync("body", "_in", new List<object?> { "abc😀", "plain" })).Should().Equal(1, 4);
        (await IdsAsync("body", "_ends_with", "😀")).Should().Equal(1);
        // The column's own collation still decides text without such a character: the stored
        // a😀b equals ab there (documented in the filter guide).
        (await IdsAsync("body", "_eq", "ab")).Should().Equal(5, 8);
    }

    [SkippableFact]
    public async Task Negations_KeepTheRowsWithoutTheEmoji()
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsAsync("body", "_ncontains", "😀")).Should().Equal(Where(b => !b.Contains("😀")));
        (await IdsAsync("body", "_neq", "abc😀")).Should().Equal(NonNull.Where(i => i != 1));
        (await IdsAsync("body", "_nin", new List<object?> { "abc😀" })).Should().Equal(NonNull.Where(i => i != 1));
        (await IdsAsync("body", "_nlike", "%😀%")).Should().Equal(Where(b => !b.Contains("😀")));
    }

    [SkippableTheory]
    [InlineData("body")]
    [InlineData("body100")]
    public async Task ASymbolEvenTheScCollationIgnores_MustOccurAsGiven(string column)
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsAsync(column, "_icontains", "✨")).Should().Equal(7);
        (await IdsAsync(column, "_ncontains", "✨")).Should().Equal(NonNull.Where(i => i != 7));
        (await IdsAsync(column, "_eq", "sparkle ✨")).Should().Equal(7);
        (await IdsAsync(column, "_in", new List<object?> { "sparkle ✨", "plain" })).Should().Equal(4, 7);
    }

    [SkippableFact]
    public async Task VarcharColumn_CannotHoldAnEmoji_SoNoRowMatchesIt()
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");

        (await IdsAsync("vbody", "_icontains", "😀")).Should().BeEmpty();
        (await IdsAsync("vbody", "_icontains", "plain")).Should().Equal(new[] { 4 }, "control: the column is searched");
    }

    [SkippableFact]
    public async Task KeyedWrite_ByAKeyWithAnEmoji_DoesNotTouchTheRowWithoutIt()
    {
        Skip.IfNot(Master is not null, "BIFROST_TEST_SQLSERVER not set");
        var writer = new MutationIntentExecutor(_pathCache, new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() });

        var update = await writer.ExecuteAsync(new MutationIntent
        {
            Table = "dbo.tags",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["code"] = "k😀", ["label"] = "two" },
            Endpoint = EndpointPath,
        });
        var delete = await writer.ExecuteAsync(new MutationIntent
        {
            Table = "dbo.tags",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["code"] = "k😀" },
            Endpoint = EndpointPath,
        });

        update.AffectedRows.Should().Be(0);
        delete.AffectedRows.Should().Be(0);
        await using var conn = new SqlConnection(_db!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT label FROM tags WHERE code = N'k' COLLATE Latin1_General_100_BIN2", conn);
        (await cmd.ExecuteScalarAsync()).Should().Be("one", "row k is not the row k😀 names");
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

/// <summary>
/// Measures, on the test server, the code points SQL Server's collations give no weight and
/// compares them with the sets <see cref="SqlServerCollations"/> embeds, so a server whose
/// weights differ fails here rather than in a filter.
/// </summary>
public sealed class SqlServerCollationWeightTests
{
    [SkippableTheory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", false)]
    [InlineData("Latin1_General_CS_AS_KS_WS", false)]
    [InlineData("Latin1_General_100_CI_AS_SC", true)]
    [InlineData("Latin1_General_100_CS_AS_KS_WS_SC", true)]
    public async Task EmbeddedWeightlessSet_IsWhatTheServerMeasures(string collation, bool version100)
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        SqlServerCollations.SupplementaryCollations.Contains(collation)
            .Should().Be(version100, "the collation name is spliced only from the allow-list");

        await using var conn = new SqlConnection(TestDatabases.MasterConnectionString(TestEngine.SqlServer)!);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "WITH n AS (SELECT TOP (65536) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS int) AS c " +
            "FROM sys.all_objects a CROSS JOIN sys.all_objects b) " +
            $"SELECT c FROM n WHERE c NOT BETWEEN 55296 AND 57343 AND (N'a' + NCHAR(c) + N'b') COLLATE {collation} = N'ab' ORDER BY c", conn);
        var measured = new List<int>();
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                measured.Add(reader.GetInt32(0));

        Func<int, bool> embedded = version100 ? SqlServerCollations.IsWeightlessIn100 : SqlServerCollations.IsWeightlessBefore100;
        var expected = Enumerable.Range(0, 65536).Where(c => c is < 0xD800 or > 0xDFFF && embedded(c)).ToList();
        measured.Should().Equal(expected);

        await using var smp = new SqlCommand(
            $"SELECT CASE WHEN N'a😀b' COLLATE {collation} = N'ab' THEN 1 ELSE 0 END", conn);
        ((int)(await smp.ExecuteScalarAsync())!).Should().Be(version100 ? 0 : 1, "😀 is weightless before version 100 only");
    }
}
