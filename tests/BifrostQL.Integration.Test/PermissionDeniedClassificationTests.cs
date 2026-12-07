using System.Data.Common;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// UI-025: a read-only login's write came back as the generic "A database error occurred"
/// (<c>DATABASE_ERROR</c>), so the desktop UI could not say why an edit failed; the SQL
/// console showed Postgres's 42501. A privilege refusal from every engine is now
/// <see cref="BifrostExecutionError.PermissionDeniedCode"/> with fixed text, read from the
/// driver's code. The refusals here are real, from a role or user granted SELECT only.
/// </summary>
public sealed class PermissionDeniedClassificationTests
{
    private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];
    private static readonly string Table = $"pd_t_{Suffix}";
    private static readonly string Reader = $"pd_ro_{Suffix}";

    private static async Task Exec(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<BifrostExecutionError> Refusal(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var act = async () => await command.ExecuteNonQueryAsync();
        var driver = (await act.Should().ThrowAsync<DbException>()).Which;
        return BifrostExecutionError.FromDatabaseException(driver);
    }

    private static void ShouldBePermissionDenied(BifrostExecutionError error)
    {
        error.ErrorCode.Should().Be(BifrostExecutionError.PermissionDeniedCode);
        error.Message.Should().Be(BifrostExecutionError.PermissionDeniedMessage);
        error.Message.Should().NotContain(Table, "the database's text names the object; it is not forwarded");
    }

    [SkippableFact]
    public async Task Postgres_select_only_role_writing_is_permission_denied()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "permission denied");
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await Exec(connection, $"CREATE TABLE {Table} (id INT PRIMARY KEY, name TEXT)");
        await Exec(connection, $"INSERT INTO {Table} VALUES (1, 'a')");
        // Roles are cluster-wide: this one is dropped below whatever the outcome.
        await Exec(connection, $"CREATE ROLE {Reader} NOLOGIN");
        try
        {
            await Exec(connection, $"GRANT SELECT ON {Table} TO {Reader}");
            await Exec(connection, $"SET ROLE {Reader}");
            ShouldBePermissionDenied(await Refusal(connection, $"UPDATE {Table} SET name = 'b' WHERE id = 1"));
            ShouldBePermissionDenied(await Refusal(connection, $"INSERT INTO {Table} VALUES (2, 'c')"));
        }
        finally
        {
            await Exec(connection, "RESET ROLE");
            await Exec(connection, $"REVOKE ALL ON {Table} FROM {Reader}");
            await Exec(connection, $"DROP ROLE {Reader}");
        }
    }

    [SkippableFact]
    public async Task SqlServer_select_only_user_writing_is_permission_denied()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "permission denied");
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await Exec(connection, $"CREATE TABLE {Table} (id INT PRIMARY KEY, name NVARCHAR(20))");
        await Exec(connection, $"INSERT INTO {Table} VALUES (1, N'a')");
        // A database user without a login lives and dies with the test database.
        await Exec(connection, $"CREATE USER {Reader} WITHOUT LOGIN");
        await Exec(connection, $"GRANT SELECT ON {Table} TO {Reader}");
        await Exec(connection, $"EXECUTE AS USER = '{Reader}'");
        ShouldBePermissionDenied(await Refusal(connection, $"UPDATE {Table} SET name = N'b' WHERE id = 1"));
        ShouldBePermissionDenied(await Refusal(connection, $"DELETE FROM {Table} WHERE id = 1"));
        await Exec(connection, "REVERT");
    }

    [SkippableFact]
    public async Task MySql_select_only_user_writing_is_permission_denied()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "permission denied");
        await using var admin = new MySqlConnection(db.ConnectionString);
        await admin.OpenAsync();
        var database = admin.Database;
        await Exec(admin, $"CREATE TABLE {Table} (id INT PRIMARY KEY, name VARCHAR(20))");
        await Exec(admin, $"INSERT INTO {Table} VALUES (1, 'a')");
        const string password = "Pd!ro-1234";
        // Users are server-wide: dropped below whatever the outcome.
        await Exec(admin, $"CREATE USER '{Reader}'@'%' IDENTIFIED BY '{password}'");
        try
        {
            await Exec(admin, $"GRANT SELECT ON `{database}`.`{Table}` TO '{Reader}'@'%'");
            var readerConnection = new MySqlConnectionStringBuilder(db.ConnectionString) { UserID = Reader, Password = password }.ConnectionString;
            await using var reader = new MySqlConnection(readerConnection);
            await reader.OpenAsync();
            ShouldBePermissionDenied(await Refusal(reader, $"UPDATE {Table} SET name = 'b' WHERE id = 1"));
            ShouldBePermissionDenied(await Refusal(reader, $"INSERT INTO {Table} VALUES (2, 'c')"));
        }
        finally
        {
            await Exec(admin, $"DROP USER '{Reader}'@'%'");
        }
    }

    [Fact]
    public async Task Sqlite_read_only_database_writing_is_permission_denied()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-pd-{Suffix}.db");
        try
        {
            await using (var setup = new SqliteConnection($"Data Source={path}"))
            {
                await setup.OpenAsync();
                await Exec(setup, $"CREATE TABLE {Table} (id INTEGER PRIMARY KEY, name TEXT)");
            }
            await using var readOnly = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            await readOnly.OpenAsync();
            ShouldBePermissionDenied(await Refusal(readOnly, $"INSERT INTO {Table} VALUES (1, 'a')"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [SkippableFact]
    public async Task Postgres_an_ordinary_syntax_error_stays_a_database_error()
    {
        // Control: classification is by the privilege code, not by every 42xxx refusal.
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "permission denied");
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        var error = await Refusal(connection, "SELEC 1");
        error.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
    }
}
