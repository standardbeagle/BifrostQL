using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// What a purge does for the rows <c>ON DELETE CASCADE</c> removes with its row, beside the engine-by-engine facts of
/// <c>DeferredErasureDialectTests</c>: a host's own history writer, rows the database leaves, and the warning at load.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class RetentionCascadeErasureTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const string Purged = "main.households { ttl: 1d after expires_at }";

    private readonly string _connectionString = $"Data Source=bifrost_cascade_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await ScalarAsync(
            """
            CREATE TABLE households (id INTEGER PRIMARY KEY, expires_at DATETIME NOT NULL);
            CREATE TABLE residents (id INTEGER PRIMARY KEY, household_id INTEGER NOT NULL REFERENCES households(id) ON DELETE CASCADE, email TEXT NOT NULL);
            CREATE TABLE letters (id INTEGER PRIMARY KEY, resident_id INTEGER NOT NULL REFERENCES residents(id) ON DELETE CASCADE, body TEXT NOT NULL);
            CREATE TABLE visits (household_id INTEGER NOT NULL REFERENCES households(id) ON DELETE CASCADE, day INTEGER NOT NULL, PRIMARY KEY (household_id, day));
            CREATE TABLE history (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL,
                changed_at DATETIME NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL);
            INSERT INTO households VALUES (1, '2000-01-01 00:00:00');
            INSERT INTO residents VALUES (10, 1, 'ann@example.com'), (11, 1, 'bob@example.com');
            INSERT INTO history (entity, entity_id, op, changed_at, after) VALUES ('main.residents', '{"id":10}', 'insert', '2026-01-01', '{"email":"ann@example.com"}');
            """);
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task AHostsOwnWriter_IsAskedToEraseEachRow_UnderItsOwnTable()
    {
        var writer = new RecordingWriter();

        (await PurgeAsync(_connectionString, writer, Purged, "main.residents { history: enabled; history-writer: recording }")).RowsPurged.Should().Be(1);

        writer.Erased.Should().BeEquivalentTo("main.residents 10 residents 1", "main.residents 11 residents 1");
    }

    [Fact]
    public async Task ManyRowsWithACompositeKey_AreErased()
    {
        await ScalarAsync("WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1500) INSERT INTO visits SELECT 1, i FROM n");

        (await PurgeAsync(_connectionString, null, Purged, "main.visits { history: enabled }", ":root { history-table: main.history }")).RowsPurged.Should().Be(1);

        (await ScalarAsync("SELECT COUNT(*) FROM visits")).Should().Be(0L);
        (await ScalarAsync("SELECT COUNT(*) FROM history WHERE entity = 'main.visits' AND op = 'erase'")).Should().Be(1500L);
    }

    [Fact]
    public async Task ATrackedHiddenTableWithoutAKey_DoesNotStopThePurge()
    {
        await ScalarAsync("CREATE TABLE notes (household_id INTEGER NOT NULL REFERENCES households(id) ON DELETE CASCADE, body TEXT)");

        (await PurgeAsync(_connectionString, null, Purged, "main.notes { visibility: hidden; history: enabled }", ":root { history-table: main.history }")).RowsPurged.Should().Be(1);
    }

    [Fact]
    public async Task ARowTheDatabaseLeaves_KeepsItsHistory()
    {
        // With its foreign keys switched off SQLite deletes the household alone.
        await PurgeAsync(_connectionString + ";Foreign Keys=False", null, Purged, "main.residents { history: enabled }", ":root { history-table: main.history }");

        (await ScalarAsync("SELECT COUNT(*) FROM households")).Should().Be(0L);
        (await ScalarAsync("SELECT COUNT(*) FROM residents")).Should().Be(2L);
        (await ScalarAsync("SELECT COUNT(*) FROM history WHERE op = 'insert' AND after IS NOT NULL")).Should().Be(1L);
        (await ScalarAsync("SELECT COUNT(*) FROM history WHERE op = 'erase'")).Should().Be(0L);
    }

    [Theory]
    [InlineData("residents", "main.letters { history: enabled }", true, "the table between is unknown")]
    [InlineData("letters", "main.residents { history: enabled }", true, "the last table is unknown")]
    [InlineData("letters", "main.residents { label: email }", false, "nothing keeps history")]
    [InlineData("households", "main.letters { history: enabled }", false, "nothing is purged")]
    public async Task ACascadeTheModelCannotFollow_IsNamedOnceAtLoad(string unknownTable, string rule, bool warns, string because)
    {
        using var capture = new ErrorSinkCapture();
        var factory = new SqliteDbConnFactory(_connectionString);
        var metadata = new MetadataLoader(new[] { rule, ":root { history-table: main.history }" }.Concat(unknownTable == "households" ? [] : [Purged]).ToArray());
        var loader = new DbModelLoader(factory, metadata);
        var read = await loader.ReadAsync();

        loader.BuildModel(read with { Tables = read.Tables.Where(table => table.DbName != unknownTable).ToList() }, metadata);

        var warnings = capture.Warnings.Where(warning => warning.Contains("ON DELETE CASCADE")).ToList();
        warnings.Should().HaveCount(warns ? 1 : 0, because);
        if (warns)
            warnings[0].Should().Contain("main.households").And.Contain($"main.{unknownTable}");
    }

    [Fact]
    public async Task ACascadeTheModelFollows_IsNotWarnedAbout()
    {
        using var capture = new ErrorSinkCapture();

        await new DbModelLoader(new SqliteDbConnFactory(_connectionString), new MetadataLoader(new[]
        {
            Purged, "main.residents { visibility: hidden }", "main.letters { history: enabled }", ":root { history-table: main.history }",
        })).LoadAsync();

        capture.Warnings.Should().NotContain(warning => warning.Contains("ON DELETE CASCADE"));
    }

    private static async Task<RetentionPurgeOutcome> PurgeAsync(string connectionString, IHistoryWriter? writer, params string[] rules)
    {
        var factory = new SqliteDbConnFactory(connectionString);
        var model = await new DbModelLoader(factory, new MetadataLoader(rules)).LoadAsync();
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model, ["dbSchema"] = DbSchema.FromModel(model), ["connFactory"] = factory,
        })));
        var history = new HistoryMutationHook(writer is null ? [] : [writer]);
        var cascades = new CascadeErasureHook(history);
        await using var services = new ServiceCollection()
            .AddSingleton(new BeforeCommitMutationHooks(new IBeforeCommitMutationHook[] { history, cascades }))
            .AddSingleton(new InTransactionMutationHooks(new IInTransactionMutationHook[] { history, cascades }))
            .BuildServiceProvider();
        var engine = new RetentionPurgeEngine(
            new QueryIntentExecutor(endpoints, new QueryTransformerService(new FilterTransformersWrap { Transformers = [] })),
            new MutationIntentExecutor(endpoints, new MutationTransformersWrap { Transformers = [] }, services), endpoints);
        return await engine.PurgeOnceAsync(model, factory, EndpointPath, CancellationToken.None);
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var command = new SqliteCommand(sql, _keepAlive);
        return await command.ExecuteScalarAsync();
    }

    private sealed class RecordingWriter : IHistoryWriter
    {
        public List<string> Erased { get; } = [];
        public string Name => "recording";
        public ValueTask WriteAsync(HistoryRecord record, MutationObserverContext context) => ValueTask.CompletedTask;

        public ValueTask EraseAsync(HistoryRecord record, MutationObserverContext context)
        {
            Erased.Add($"{record.Entity} {record.Key["id"]} {context.Table.DbName} {context.AffectedRows}");
            return ValueTask.CompletedTask;
        }
    }
}
