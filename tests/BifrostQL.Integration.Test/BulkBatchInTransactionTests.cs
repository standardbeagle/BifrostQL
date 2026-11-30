using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Resolvers.BulkBatch;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The set-based batch executors' in-transaction mode (<see cref="IBulkBatchExecutor.TryExecuteInTransactionAsync"/>),
/// which a mutation operation's <c>DeltaAsync</c> uses: every statement joins the caller's
/// transaction, so the caller's rollback undoes the whole batch and nothing commits on its own
/// (MySQL commits implicitly on ALTER TABLE, CREATE INDEX and TRUNCATE, even on a temporary
/// table); a staging failure leaves the transaction usable; the staging tables are gone after.
/// </summary>
public abstract class BulkBatchInTransactionTestBase : IAsyncLifetime
{
    protected abstract string? MasterConnectionString { get; }
    protected abstract Task CreateDatabaseAsync(string dbName);
    protected abstract Task DropDatabaseAsync(string dbName);
    protected abstract IDbConnFactory CreateConnFactory(string dbName);
    /// <summary>Counts the session's temporary tables whose name starts with bifrost_ (SQL Server:
    /// #bifrost_), or null where the engine has no catalog of them (MySQL lists a session's
    /// temporary tables under generated #sql names only).</summary>
    protected abstract string? CountStagingTablesSql { get; }

    private string? _dbName;
    private IDbConnFactory _connFactory = null!;

    private const string Ddl = "CREATE TABLE items (id INT NOT NULL PRIMARY KEY, label VARCHAR(50) NOT NULL)";
    private const string Seed = "INSERT INTO items (id, label) VALUES (1,'a'),(2,'b'),(3,'c'),(4,'d'),(5,'e')";

    public async Task InitializeAsync()
    {
        if (MasterConnectionString is null) return;
        _dbName = $"bifrost_bulktx_{Guid.NewGuid():N}";
        await CreateDatabaseAsync(_dbName);
        _connFactory = CreateConnFactory(_dbName);
        await using var conn = await OpenAsync();
        await ExecAsync(conn, null, Ddl);
        await ExecAsync(conn, null, Seed);
    }

    public async Task DisposeAsync()
    {
        if (_dbName is not null) await DropDatabaseAsync(_dbName);
    }

    private async Task<DbConnection> OpenAsync()
    {
        var conn = _connFactory.GetConnection();
        await conn.OpenAsync();
        return conn;
    }

    private static async Task<object?> ExecAsync(DbConnection conn, DbTransaction? tx, string sql, bool scalar = false)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return scalar ? await cmd.ExecuteScalarAsync() : await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> StateAsync()
    {
        await using var conn = await OpenAsync();
        return await StateAsync(conn, null);
    }

    private static async Task<string> StateAsync(DbConnection conn, DbTransaction? tx)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id, label FROM items ORDER BY id";
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add($"{Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture)}={reader.GetString(1)}");
        return string.Join(",", rows);
    }

    private const string Seeded = "1=a,2=b,3=c,4=d,5=e";

    /// <summary>Updates 1–3 to "u", deletes 4, inserts 10: three op groups, five staged rows.</summary>
    private BulkBatchPlan Plan(string updateColumn = "label")
    {
        var none = Array.Empty<SqlParameterInfo>();
        var rows = new List<BulkStagedAction>
        {
            new(0, BulkOpCode.Update, 0, false, new Dictionary<string, object?> { ["id"] = 1, [updateColumn] = "u" }),
            new(1, BulkOpCode.Update, 0, false, new Dictionary<string, object?> { ["id"] = 2, [updateColumn] = "u" }),
            new(2, BulkOpCode.Update, 0, false, new Dictionary<string, object?> { ["id"] = 3, [updateColumn] = "u" }),
            new(3, BulkOpCode.Delete, 1, false, new Dictionary<string, object?> { ["id"] = 4 }),
            new(4, BulkOpCode.Insert, 2, false, new Dictionary<string, object?> { ["id"] = 10, [updateColumn] = "new" }),
        };
        var groups = new List<BulkOpGroup>
        {
            new(BulkOpCode.Update, 0, new[] { updateColumn }, new[] { "id" }, "", none),
            new(BulkOpCode.Delete, 1, Array.Empty<string>(), new[] { "id" }, "", none),
            new(BulkOpCode.Insert, 2, new[] { "id", updateColumn }, Array.Empty<string>(), "", none),
        };
        return new BulkBatchPlan(DefaultSchema, "items", new[] { "id", updateColumn }, rows, groups);
    }

    protected abstract string DefaultSchema { get; }

    [SkippableFact]
    public async Task InTransaction_AppliesTheBatch_AndCommitsOnlyWithTheCaller()
    {
        Skip.If(MasterConnectionString is null, "database not configured");
        var executor = _connFactory.BulkBatchExecutor!;

        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var result = await executor.TryExecuteInTransactionAsync(Plan(), conn, tx, CancellationToken.None);

        result.Should().NotBeNull("this executor joins a caller's transaction");
        result!.TotalAffected.Should().Be(5);
        result.AffectedSeqs.Should().BeEquivalentTo(new[] { 0, 1, 2, 3 });
        if (CountStagingTablesSql is { } countStaging)
            Convert.ToInt32(await ExecAsync(conn, tx, countStaging, scalar: true), CultureInfo.InvariantCulture)
                .Should().Be(0, "the staging tables are dropped, since the caller's connection outlives the batch");
        (await StateAsync(conn, tx)).Should().Be("1=u,2=u,3=u,5=e,10=new");

        await tx.CommitAsync();
        (await StateAsync()).Should().Be("1=u,2=u,3=u,5=e,10=new");
    }

    [SkippableFact]
    public async Task InTransaction_TheCallersRollbackUndoesTheWholeBatch()
    {
        Skip.If(MasterConnectionString is null, "database not configured");
        var executor = _connFactory.BulkBatchExecutor!;

        await using (var conn = await OpenAsync())
        await using (var tx = await conn.BeginTransactionAsync())
        {
            // A write of the caller's own before the batch: an implicit commit anywhere in the
            // batch (MySQL's ALTER TABLE / CREATE INDEX / TRUNCATE) would make it permanent.
            await ExecAsync(conn, tx, "UPDATE items SET label = 'caller' WHERE id = 5");
            await executor.TryExecuteInTransactionAsync(Plan(), conn, tx, CancellationToken.None);
            await tx.RollbackAsync();
        }

        (await StateAsync()).Should().Be(Seeded, "no statement of the batch committed on its own");
    }

    [SkippableFact]
    public async Task InTransaction_AStagingFailure_LeavesTheTransactionUsable()
    {
        Skip.If(MasterConnectionString is null, "database not configured");
        var executor = _connFactory.BulkBatchExecutor!;

        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await ExecAsync(conn, tx, "UPDATE items SET label = 'before' WHERE id = 5");

        // The staging clone selects a column the table does not have, so the staging DDL fails.
        var act = () => executor.TryExecuteInTransactionAsync(Plan("no_such_column"), conn, tx, CancellationToken.None);
        await act.Should().ThrowAsync<BulkBatchStagingException>();

        // The caller's earlier write survives and the transaction still takes statements.
        await ExecAsync(conn, tx, "UPDATE items SET label = 'after' WHERE id = 1");
        await tx.CommitAsync();
        (await StateAsync()).Should().Be("1=after,2=b,3=c,4=d,5=before");
    }
}

public sealed class PostgresBulkBatchInTransactionTests : BulkBatchInTransactionTestBase
{
    protected override string? MasterConnectionString => Environment.GetEnvironmentVariable("BIFROST_TEST_POSTGRES");
    protected override string DefaultSchema => "public";

    protected override async Task CreateDatabaseAsync(string dbName)
    {
        await using var conn = new Npgsql.NpgsqlConnection(MasterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
        await cmd.ExecuteNonQueryAsync();
    }

    protected override Task DropDatabaseAsync(string dbName) => TestDatabaseDrop.PostgresAsync(MasterConnectionString!, dbName);

    protected override IDbConnFactory CreateConnFactory(string dbName)
        => new BifrostQL.Ngsql.PostgresDbConnFactory(
            new Npgsql.NpgsqlConnectionStringBuilder(MasterConnectionString!) { Database = dbName }.ConnectionString);

    protected override string? CountStagingTablesSql =>
        "SELECT count(*) FROM pg_class WHERE relpersistence = 't' AND relkind = 'r' AND relname LIKE 'bifrost\\_%' AND pg_table_is_visible(oid)";
}

public sealed class MySqlBulkBatchInTransactionTests : BulkBatchInTransactionTestBase
{
    protected override string? MasterConnectionString => Environment.GetEnvironmentVariable("BIFROST_TEST_MYSQL");
    protected override string DefaultSchema => _schema;
    private string _schema = "";

    protected override async Task CreateDatabaseAsync(string dbName)
    {
        _schema = dbName;
        await using var conn = new MySqlConnector.MySqlConnection(MasterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE `{dbName}`";
        await cmd.ExecuteNonQueryAsync();
    }

    protected override Task DropDatabaseAsync(string dbName) => TestDatabaseDrop.MySqlAsync(MasterConnectionString!, dbName);

    protected override IDbConnFactory CreateConnFactory(string dbName)
        => new BifrostQL.MySql.MySqlDbConnFactory(
            new MySqlConnector.MySqlConnectionStringBuilder(MasterConnectionString!) { Database = dbName }.ConnectionString);

    protected override string? CountStagingTablesSql => null;
}

public sealed class SqlServerBulkBatchInTransactionTests : BulkBatchInTransactionTestBase
{
    protected override string? MasterConnectionString => Environment.GetEnvironmentVariable("BIFROST_TEST_SQLSERVER");
    protected override string DefaultSchema => "dbo";

    protected override async Task CreateDatabaseAsync(string dbName)
    {
        await using var conn = new Microsoft.Data.SqlClient.SqlConnection(MasterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE [{dbName}]";
        await cmd.ExecuteNonQueryAsync();
    }

    protected override Task DropDatabaseAsync(string dbName) => TestDatabaseDrop.SqlServerAsync(MasterConnectionString!, dbName);

    protected override IDbConnFactory CreateConnFactory(string dbName)
        => new BifrostQL.SqlServer.SqlServerDbConnFactory(
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(MasterConnectionString!) { InitialCatalog = dbName }.ConnectionString);

    // A session's #temp table is visible to it as tempdb..#name, so OBJECT_ID finds only this session's.
    protected override string? CountStagingTablesSql =>
        "SELECT count(*) FROM tempdb.sys.tables t WHERE t.name LIKE '#bifrost[_]%' AND OBJECT_ID('tempdb..' + LEFT(t.name, CHARINDEX('___', t.name + '___') - 1)) = t.object_id";
}
