using BifrostQL.Core.Forms;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The readers of a link outside query SQL take every column pair of a composite key too. The
/// foreign key references <c>orders(tenant_id, id)</c>, so its first column alone is not even the
/// parent's primary key.
/// </summary>
public sealed class CompositeLinkReaderTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bifrost-composite-{Guid.NewGuid():N}.db");
    private SqliteDbConnFactory _factory = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = new SqliteDbConnFactory($"Data Source={_dbPath}");
        foreach (var sql in new[]
        {
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, note TEXT NOT NULL, UNIQUE (tenant_id, id))",
            """
            CREATE TABLE lines (
                id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, order_id INTEGER NOT NULL, qty INTEGER NOT NULL,
                FOREIGN KEY (tenant_id, order_id) REFERENCES orders(tenant_id, id))
            """,
            // Order 1 belongs to tenant 2 and order 2 to tenant 1: matching lines.tenant_id to
            // orders.id swaps their lines.
            "INSERT INTO orders (id, tenant_id, note) VALUES (1, 2, 'one'), (2, 1, 'two')",
            "INSERT INTO lines (id, tenant_id, order_id, qty) VALUES (10, 2, 1, 5), (11, 2, 1, 6), (20, 1, 2, 7)",
        })
            await RawSqlExecutor.ExecuteAsync(_factory, sql, null, 30, 1000);
        _model = await new DbModelLoader(_factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task TreeSync_ReconcilesTheSubmittedRowsOwnChildren()
    {
        var orders = _model.GetTableFromDbName("orders");
        var lines = orders.MultiLinks.Single().Key;
        var tree = new Dictionary<string, object?>
        {
            ["id"] = 1L,
            [lines] = new List<Dictionary<string, object?>> { new() { ["id"] = 10L, ["qty"] = 50L } },
        };

        await using (var conn = _factory.GetConnection())
        {
            await conn.OpenAsync();
            var existing = await new TreeSyncStateLoader(_factory.Dialect, _model, new Dictionary<string, object?>())
                .LoadAsync(orders, tree, conn);
            var operations = new TreeSyncEngine(_model).ComputeOperations(orders, tree, existing);
            await new TreeSyncExecutor(_factory.Dialect).ExecuteAsync(operations, _factory);
        }

        await using var check = _factory.GetConnection();
        await check.OpenAsync();
        await using var command = check.CreateCommand();
        command.CommandText = "SELECT group_concat(id || ':' || qty) FROM (SELECT id, qty FROM lines ORDER BY id)";
        (await command.ExecuteScalarAsync()).Should().Be("10:50,20:7");
    }

    [Fact]
    public void Forms_DoNotOfferOneColumnOfACompositeKeyAsAForeignKey()
    {
        var lines = _model.GetTableFromDbName("lines");

        foreach (var column in lines.Columns)
            ForeignKeyHandler.IsForeignKey(column, lines).Should().BeFalse(column.ColumnName);
    }
}
