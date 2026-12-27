using BifrostQL.MySql;
using Xunit;

namespace BifrostQL.Integration.Test.FullIntegration;

/// <summary>
/// End-to-end lookup-table enum coverage on MySQL.
/// Only runs when BIFROST_TEST_MYSQL is set.
/// </summary>
[Collection("MySqlEnumColumn")]
public class MySqlEnumColumnTests : EnumColumnIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql))
        {
            Assert.SkipWhen(true, "BIFROST_TEST_MYSQL environment variable not set");
            return;
        }

        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "enum_int");
        var factory = new MySqlDbConnFactory(_db.ConnectionString);
        await base.InitializeAsync(factory, CreateSchemaAsync, SeedDataAsync, EnumMetadataRules);
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    // Lowercase identifiers: MySQL on Linux is case-sensitive by default.
    private static async Task CreateSchemaAsync(System.Data.Common.DbConnection conn)
    {
        var statements = new[]
        {
            @"CREATE TABLE status (
                id INT AUTO_INCREMENT PRIMARY KEY,
                code VARCHAR(50) NOT NULL UNIQUE
            )",
            "INSERT INTO status (code) VALUES ('active'), ('inactive')",
            @"CREATE TABLE orders (
                id INT AUTO_INCREMENT PRIMARY KEY,
                status VARCHAR(50) NULL,
                CONSTRAINT fk_orders_status FOREIGN KEY (status) REFERENCES status(code)
            )",
        };
        foreach (var statement in statements)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = statement;
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task SeedDataAsync(System.Data.Common.DbConnection conn)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO orders (status) VALUES ('active'), ('active'), ('inactive')";
        await cmd.ExecuteNonQueryAsync();
    }
}
