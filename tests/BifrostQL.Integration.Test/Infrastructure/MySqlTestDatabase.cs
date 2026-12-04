using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.MySql;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// MySQL test database from <see cref="TestDatabases.CreateAsync"/> (BIFROST_TEST_MYSQL), with
/// the shared <see cref="TestSchema"/> created and seeded. One per test class (via
/// <see cref="DatabaseFixture{TDatabase}"/>): dropped when the class passed, kept when it failed.
/// </summary>
public sealed class MySqlTestDatabase : IIntegrationTestDatabase
{
    private TestDatabase? _database;

    public IDbConnFactory ConnFactory { get; private set; } = null!;
    public ISqlDialect Dialect => MySqlDialect.Instance;
    public IDbModel DbModel { get; private set; } = null!;
    public string ProviderName => "MySQL";

    public static string? ConnectionString => TestDatabases.MasterConnectionString(TestEngine.MySql);

    public async ValueTask InitializeAsync()
    {
        _database = await TestDatabases.CreateAsync(TestEngine.MySql, "shared_schema");
        ConnFactory = new MySqlDbConnFactory(_database.ConnectionString);
        DbModel = TestSchema.BuildDbModel();

        using var conn = ConnFactory.GetConnection();
        await conn.OpenAsync();

        // MySQL needs statements executed individually
        var ddl = TestSchema.GetCreateTablesSql(Dialect);
        foreach (var statement in ddl.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.IsNullOrWhiteSpace(statement)) continue;
            var cmd = conn.CreateCommand();
            cmd.CommandText = statement;
            await cmd.ExecuteNonQueryAsync();
        }

        await TestSchema.SeedDataAsync(conn, Dialect);
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }
}
