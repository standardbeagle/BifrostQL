using BifrostQL.Core.Model;
using Xunit;

namespace BifrostQL.Integration.Test.FullIntegration;

/// <summary>
/// End-to-end lookup-table enum coverage on SQL Server.
/// Only runs when BIFROST_TEST_SQLSERVER is set.
/// </summary>
[Collection("SqlServerEnumColumn")]
public class SqlServerEnumColumnTests : EnumColumnIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.SqlServer))
        {
            Assert.SkipWhen(true, "BIFROST_TEST_SQLSERVER environment variable not set");
            return;
        }

        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "enum_int");
        var factory = new SqlServerDbConnFactory(_db.ConnectionString);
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
    id INT IDENTITY(1,1) PRIMARY KEY,
    code NVARCHAR(50) NOT NULL UNIQUE
);
INSERT INTO status (code) VALUES ('active'), ('inactive');

CREATE TABLE orders (
    id INT IDENTITY(1,1) PRIMARY KEY,
    status NVARCHAR(50) NULL,
    CONSTRAINT FK_Orders_Status FOREIGN KEY (status) REFERENCES status(code)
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
