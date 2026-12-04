using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// SQL Server test database from <see cref="TestDatabases.CreateAsync"/> (BIFROST_TEST_SQLSERVER),
/// with the shared <see cref="TestSchema"/> created and seeded. One per test class (via
/// <see cref="DatabaseFixture{TDatabase}"/>): dropped when the class passed, kept when it failed.
/// </summary>
public sealed class SqlServerTestDatabase : IIntegrationTestDatabase
{
    private TestDatabase? _database;

    public IDbConnFactory ConnFactory { get; private set; } = null!;
    public ISqlDialect Dialect => SqlServerDialect.Instance;
    public IDbModel DbModel { get; private set; } = null!;
    public string ProviderName => "SQL Server";

    public static string? ConnectionString => TestDatabases.MasterConnectionString(TestEngine.SqlServer);

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabases.CreateAsync(TestEngine.SqlServer, "shared_schema");
        ConnFactory = new SqlServerDbConnFactory(_database.ConnectionString);
        DbModel = TestSchema.BuildDbModel();

        using var conn = ConnFactory.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = TestSchema.GetCreateTablesSql(Dialect);
        await cmd.ExecuteNonQueryAsync();
        await TestSchema.SeedDataAsync(conn, Dialect);
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }
}
