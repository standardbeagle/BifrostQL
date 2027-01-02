using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.History;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// What the server logs when an erasure finds entries under the row's key that do not name the row's tenant. Which
/// entries go and which stay is proven per database in <c>HistoryTrailKeyDialectTests</c>. The same for the undo store,
/// with <c>DeferredErasureDialectTests</c>.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class HistoryTrailPurgeTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_history_trail_purge_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _connection = null!;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection(ConnString);
        await _connection.OpenAsync();
        await ExecAsync(
            """
            CREATE TABLE parts (code TEXT PRIMARY KEY, tenant_id INTEGER NOT NULL, version INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE trail (
                id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL COLLATE NOCASE, op TEXT NOT NULL,
                actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL,
                tenant_id INTEGER NULL);
            CREATE TABLE change_sets (
                id INTEGER PRIMARY KEY, state TEXT NOT NULL, undo_window_expires_at TEXT NOT NULL, requester TEXT NULL,
                tenant TEXT NULL, tables TEXT NOT NULL, created_at TEXT NOT NULL, applied_at TEXT NULL, reversed_at TEXT NULL);
            CREATE TABLE change_set_deltas (
                id INTEGER PRIMARY KEY, change_set_id INTEGER NOT NULL, "table" TEXT NOT NULL, pk TEXT NOT NULL, op TEXT NOT NULL,
                inverse_op TEXT NOT NULL, before_image TEXT NULL, after_image TEXT NULL, created_at TEXT NOT NULL);
            """);
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task AnErasure_LogsTheEntriesItKept()
    {
        await EntryAsync(11, "M1", tenant: "1");
        await EntryAsync(12, "M1", tenant: "NULL");
        await EntryAsync(13, "M1", tenant: "2");
        await EntryAsync(14, "m1", tenant: "NULL");

        using var log = new ErrorSinkCapture();
        await EraseAsync("M1", tenant: 1L);

        (await IdsAsync()).Should().Equal(12, 13, 14);
        log.Warnings.Should().ContainSingle().Which.Should()
            .Contain("'main.parts'").And.Contain("'main.trail'")
            .And.Contain("1 with no value in 'tenant_id'").And.Contain("1 with another value")
            .And.Contain("Entry ids: 12, 13.", "an entry of another key is no finding")
            .And.NotContain("M1", "a key may name a person");
    }

    [Fact]
    public async Task AnErasure_LogsNothing_WhenItErasedEveryEntryOfTheRow()
    {
        await EntryAsync(11, "M1", tenant: "1");
        await EntryAsync(12, "m1", tenant: "2");

        using var log = new ErrorSinkCapture();
        await EraseAsync("M1", tenant: 1L);

        (await IdsAsync()).Should().Equal(12);
        log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnErasure_LogsTheUndoRecordsItKept(bool byTheScrub)
    {
        await ExecAsync(
            """
            INSERT INTO change_set_deltas(id, change_set_id, "table", pk, op, inverse_op, after_image, created_at) VALUES
                (21, 1, 'main.parts', '{"code":"M1"}', 'insert', 'delete', '{"code":"M1","tenant_id":1}', '2026-01-01'),
                (22, 1, 'main.parts', '{"code":"M1"}', 'insert', 'delete', '{"code":"M1"}', '2026-01-01'),
                (23, 1, 'main.parts', '{"code":"M1"}', 'insert', 'delete', '{"code":"M1","tenant_id":2}', '2026-01-01'),
                (24, 1, 'main.parts', '{"code":"m1"}', 'insert', 'delete', '{"code":"m1","tenant_id":2}', '2026-01-01')
            """);
        var factory = new SqliteDbConnFactory(ConnString);
        var model = await DeferrableModelAsync(factory);

        using var log = new ErrorSinkCapture();
        if (byTheScrub)
        {
            await ExecAsync("INSERT INTO trail(entity, entity_id, op, changed_at, tenant_id) VALUES ('main.parts', '{\"code\":\"M1\"}', 'erase', '2026-01-02', 1)");
            (await DeferredErasedRows.ClearRecordedErasuresAsync(model, factory)).Should().Be(1);
        }
        else
            await DeferredErasedRows.ClearRowsAsync(
                new MutationObserverContext
                {
                    Table = model.GetTableFromDbName("parts"),
                    MutationType = MutationType.Delete,
                    Data = new Dictionary<string, object?>(),
                    Result = null,
                    MutationState = new Dictionary<string, object?>(),
                    UserContext = new Dictionary<string, object?>(),
                    Connection = _connection,
                    Model = model,
                    Dialect = factory.Dialect,
                },
                model.GetTableFromDbName("parts"), [new Dictionary<string, object?> { ["code"] = "M1", ["tenant_id"] = 1L }]);

        (await IdsAsync("SELECT id FROM change_set_deltas WHERE inverse_op <> 'erased' ORDER BY id")).Should().Equal(22, 23, 24);
        log.Warnings.Should().ContainSingle().Which.Should()
            .Contain("'main.parts'").And.Contain("'main.change_set_deltas'")
            .And.Contain("1 with no value in 'tenant_id'").And.Contain("1 with another value")
            .And.Contain("Entry ids: 22, 23.", "a record of another key is no finding")
            .And.NotContain("M1", "a key may name a person");
    }

    private const string PurgesOwnDelete = "(33, 1, 'main.parts', '{\"code\":\"M1\"}', 'delete', 'insert', '{\"code\":\"M1\",\"tenant_id\":1}', NULL, '2026-01-02 00:00:01')";

    /// <summary>
    /// An old <c>erase</c> entry that names no tenant clears nothing. The purge wrote its own delete just after the
    /// entry, so that record is the erased row's too; what follows it under the key is a new row's.
    /// </summary>
    [Theory]
    [InlineData("the purge's own delete", "31, 32, 33", PurgesOwnDelete)]
    [InlineData("a new row after the purge's own delete", "31, 32, 33", PurgesOwnDelete,
        "(34, 1, 'main.parts', '{\"code\":\"M1\"}', 'insert', 'delete', NULL, '{\"code\":\"M1\",\"tenant_id\":1}', '2026-01-02 00:00:10')",
        "(35, 1, 'main.parts', '{\"code\":\"M1\"}', 'delete', 'insert', '{\"code\":\"M1\",\"tenant_id\":1}', NULL, '2026-01-02 00:00:20')")]
    [InlineData("a new row whose insert names no tenant, after a purge that recorded no delete", "31, 32",
        "(34, 1, 'main.parts', '{\"code\":\"M1\"}', 'insert', 'delete', NULL, '{\"code\":\"M1\"}', '2026-01-02 00:00:10')",
        "(35, 1, 'main.parts', '{\"code\":\"M1\"}', 'delete', 'insert', '{\"code\":\"M1\",\"tenant_id\":1}', NULL, '2026-01-02 00:00:20')")]
    [InlineData("a delete too late to be the purge's", "31, 32",
        "(35, 1, 'main.parts', '{\"code\":\"M1\"}', 'delete', 'insert', '{\"code\":\"M1\",\"tenant_id\":1}', NULL, '2026-01-02 00:01:01')")]
    public async Task AScrub_NamesEveryRecordItKeptOfAnErasureWithoutATenant(string because, string named, params string[] later)
    {
        await ExecAsync(
            $$"""
            INSERT INTO trail(entity, entity_id, op, changed_at, tenant_id) VALUES ('main.parts', '{"code":"M1"}', 'erase', '2026-01-02 00:00:00', NULL);
            INSERT INTO change_set_deltas(id, change_set_id, "table", pk, op, inverse_op, before_image, after_image, created_at) VALUES
                (31, 1, 'main.parts', '{"code":"M1"}', 'insert', 'delete', NULL, '{"code":"M1","tenant_id":1}', '2026-01-01'),
                (32, 1, 'main.parts', '{"code":"M1"}', 'update', 'update', '{"code":"M1","tenant_id":1}', '{"code":"M1","tenant_id":1}', '2026-01-01'),
                {{string.Join(",\n", later)}}
            """);

        using var log = new ErrorSinkCapture();
        (await ScrubAsync()).Should().Be(0);

        log.Warnings.Should().ContainSingle().Which.Should().Contain($"Entry ids: {named}.", because);
    }

    /// <summary>The key was erased twice, and only the first entry names the tenant.</summary>
    [Fact]
    public async Task AScrub_NamesTheRecordsOfALaterErasureWithoutATenant_WhenAnEarlierOneNamesIt()
    {
        await ExecAsync(
            """
            INSERT INTO trail(entity, entity_id, op, changed_at, tenant_id) VALUES
                ('main.parts', '{"code":"M1"}', 'erase', '2026-01-02', 1), ('main.parts', '{"code":"M1"}', 'erase', '2026-01-04', NULL);
            INSERT INTO change_set_deltas(id, change_set_id, "table", pk, op, inverse_op, before_image, after_image, created_at) VALUES
                (41, 1, 'main.parts', '{"code":"M1"}', 'insert', 'delete', NULL, '{"code":"M1","tenant_id":1}', '2026-01-01'),
                (42, 1, 'main.parts', '{"code":"M1"}', 'insert', 'delete', NULL, '{"code":"M1","tenant_id":1}', '2026-01-03'),
                (43, 1, 'main.parts', '{"code":"M1"}', 'delete', 'insert', '{"code":"M1","tenant_id":1}', NULL, '2026-01-04 00:00:01')
            """);

        using var log = new ErrorSinkCapture();
        (await ScrubAsync()).Should().Be(1);

        log.Warnings.Should().ContainSingle().Which.Should().Contain("Entry ids: 42, 43.");
    }

    [Fact]
    public async Task AnErasureOfMoreEntriesThanOneStatementNames_ErasesThemAll()
    {
        await ExecAsync(
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1201)
            INSERT INTO trail(id, entity, entity_id, op, changed_at, tenant_id)
            SELECT i, 'main.parts', '{"code":"M1"}', 'update', '2026-01-01', 1 FROM n
            """);

        await EraseAsync("M1", tenant: 1L);

        (await IdsAsync()).Should().BeEmpty();
    }

    private static async Task<int> ScrubAsync()
    {
        var factory = new SqliteDbConnFactory(ConnString);
        return await DeferredErasedRows.ClearRecordedErasuresAsync(await DeferrableModelAsync(factory), factory);
    }

    private static Task<IDbModel> DeferrableModelAsync(SqliteDbConnFactory factory)
        => new DbModelLoader(factory, new MetadataLoader(new[]
        {
            "main.parts { tenant-filter: tenant_id; history: enabled; deferrable: enabled; undo-window: 90d; concurrency-token: version }",
            ":root { history-table: main.trail }",
        })).LoadAsync();

    private async Task EraseAsync(string code, object tenant)
    {
        var factory = new SqliteDbConnFactory(ConnString);
        var model = await new DbModelLoader(factory, new MetadataLoader(new[]
        {
            "main.parts { tenant-filter: tenant_id; history: enabled }", ":root { history-table: main.trail }",
        })).LoadAsync();
        var parts = model.GetTableFromDbName("parts");
        await using var transaction = (SqliteTransaction)await _connection.BeginTransactionAsync();
        await new HistoryTableWriter().EraseAsync(
            new HistoryRecord(parts, new Dictionary<string, object?> { ["code"] = code }, MutationType.Delete, null,
                new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), null, null, Array.Empty<string>(), "tenant_id", tenant),
            new MutationObserverContext
            {
                Table = parts,
                MutationType = MutationType.Delete,
                Data = new Dictionary<string, object?>(),
                Result = null,
                MutationState = new Dictionary<string, object?>(),
                UserContext = new Dictionary<string, object?>(),
                Connection = _connection,
                Transaction = transaction,
                Model = model,
                Dialect = factory.Dialect,
            });
        await transaction.CommitAsync();
    }

    private Task EntryAsync(int id, string code, string tenant)
        => ExecAsync(
            "INSERT INTO trail(id, entity, entity_id, op, changed_at, tenant_id) " +
            $"VALUES ({id}, 'main.parts', '{{\"code\":\"{code}\"}}', 'update', '2026-01-01', {tenant})");

    private async Task ExecAsync(string sql)
    {
        await using var command = new SqliteCommand(sql, _connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The ids of the entries left, without the erase marker.</summary>
    private async Task<List<long>> IdsAsync(string sql = "SELECT id FROM trail WHERE op <> 'erase' ORDER BY id")
    {
        await using var command = new SqliteCommand(sql, _connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetInt64(0));
        return ids;
    }
}
