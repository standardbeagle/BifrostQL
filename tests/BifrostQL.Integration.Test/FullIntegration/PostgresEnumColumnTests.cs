using BifrostQL.Ngsql;
using Xunit;

namespace BifrostQL.Integration.Test.FullIntegration;

/// <summary>
/// End-to-end lookup-table enum coverage on PostgreSQL.
/// Only runs when BIFROST_TEST_POSTGRES is set.
/// </summary>
[Collection("PostgresEnumColumn")]
public class PostgresEnumColumnTests : EnumColumnIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.Postgres))
        {
            Assert.SkipWhen(true, "BIFROST_TEST_POSTGRES environment variable not set");
            return;
        }

        _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "enum_int");
        var factory = new PostgresDbConnFactory(_db.ConnectionString);
        await base.InitializeAsync(factory, CreateSchemaAsync, SeedDataAsync, EnumMetadataRules);
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    private static async Task CreateSchemaAsync(System.Data.Common.DbConnection conn)
    {
        var ddl = @"
CREATE TABLE status (
    id SERIAL PRIMARY KEY,
    code VARCHAR(50) NOT NULL UNIQUE
);
INSERT INTO status (code) VALUES ('active'), ('inactive');

CREATE TABLE orders (
    id SERIAL PRIMARY KEY,
    status VARCHAR(50) NULL,
    CONSTRAINT fk_orders_status FOREIGN KEY (status) REFERENCES status(code)
);
";
        var cmd = conn.CreateCommand();
        cmd.CommandText = ddl;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task SeedDataAsync(System.Data.Common.DbConnection conn)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO orders (status) VALUES ('active'), ('active'), ('inactive');";
        await cmd.ExecuteNonQueryAsync();
    }
}
