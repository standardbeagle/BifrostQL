using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.History;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// What the server logs when an erasure finds entries under the row's key that do not name the row's tenant. Which
/// entries go and which stay is proven per database in <c>HistoryTrailKeyDialectTests</c>.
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
            CREATE TABLE parts (code TEXT PRIMARY KEY, tenant_id INTEGER NOT NULL, email TEXT NULL);
            CREATE TABLE trail (
                id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL COLLATE NOCASE, op TEXT NOT NULL,
                actor TEXT NULL, changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL,
                tenant_id INTEGER NULL);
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
    public async Task AClear_LogsTheEntriesItLeft_ThatHoldAValueOfTheClearedColumns()
    {
        foreach (var (id, code, tenant) in new[] { (11, "M1", "1"), (12, "M1", "NULL"), (13, "M1", "2"), (14, "m1", "NULL"), (15, "M1", "2") })
            await EntryAsync(id, code, tenant);
        await ExecAsync("""UPDATE trail SET after = CASE id WHEN 15 THEN '{"code":"M1","email":null}' ELSE '{"code":"M1","email":"ann@example.com"}' END""");

        using var log = new ErrorSinkCapture();
        await EraseAsync("M1", tenant: 1L, clear: true);

        (await IdsAsync("after LIKE '%ann%'")).Should().Equal(12, 13, 14);
        log.Warnings.Should().ContainSingle().Which.Should()
            .Contain("A clear of 1 row(s) of 'main.parts' kept 2 entries of 'main.trail' under the same key")
            .And.Contain("1 with no value in 'tenant_id'").And.Contain("1 with another value")
            .And.Contain("Entry ids: 12, 13.", "an entry without a value has nothing to clear")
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

    private async Task EraseAsync(string code, object tenant, bool clear = false)
    {
        var factory = new SqliteDbConnFactory(ConnString);
        var model = await new DbModelLoader(factory, new MetadataLoader(new[]
        {
            "main.parts { tenant-filter: tenant_id; history: enabled }", ":root { history-table: main.trail }",
        })).LoadAsync();
        var parts = model.GetTableFromDbName("parts");
        await using var transaction = (SqliteTransaction)await _connection.BeginTransactionAsync();
        var (record, context) = (
            new HistoryRecord(parts, new Dictionary<string, object?> { ["code"] = code }, clear ? MutationType.Update : MutationType.Delete, null,
                new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), null, null, clear ? new[] { "email" } : Array.Empty<string>(), "tenant_id", tenant),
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
        await (clear ? new HistoryTableWriter().ClearAsync(record, context) : new HistoryTableWriter().EraseAsync(record, context));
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
    private async Task<List<long>> IdsAsync(string where = "op <> 'erase'")
    {
        await using var command = new SqliteCommand($"SELECT id FROM trail WHERE {where} ORDER BY id", _connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await reader.ReadAsync())
            ids.Add(reader.GetInt64(0));
        return ids;
    }
}
