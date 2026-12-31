using BifrostQL.TestDb;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A shipped PostgreSQL seed that inserts explicit ids leaves each identity sequence past them, so
/// the first row a user adds does not collide with a seeded one.
/// </summary>
public sealed class PostgresSeedSampleTests
{
    [Theory]
    [InlineData("org-model-postgres-seed-sample.sql")]
    [InlineData("membership-manager-postgres-seed-sample.sql")]
    public async Task EveryIdentityColumn_ContinuesAfterTheSeededRows(string file)
    {
        Assert.SkipWhen(TestDatabases.MasterConnectionString(TestEngine.Postgres) is null,
            "BIFROST_TEST_POSTGRES environment variable not set");
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "seed_sample");
        await db.ExecuteAsync(await File.ReadAllTextAsync(
            Path.Combine(RepoRoot(), "src", "BifrostQL.UI", "Schemas", file)));

        await using var conn = db.CreateConnection();
        await conn.OpenAsync();
        var identities = new List<(string Table, string Column)>();
        await using (var list = conn.CreateCommand())
        {
            list.CommandText = "SELECT table_name, column_name FROM information_schema.columns " +
                               "WHERE table_schema = 'public' AND is_identity = 'YES'";
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                identities.Add((reader.GetString(0), reader.GetString(1)));
        }

        identities.Should().NotBeEmpty("control: the seed creates identity columns");
        var colliding = new List<string>();
        foreach (var (table, column) in identities)
        {
            await using var next = conn.CreateCommand();
            next.CommandText = $"SELECT nextval(pg_get_serial_sequence('{table}', '{column}')) " +
                               $"> (SELECT coalesce(max({column}), 0) FROM {table})";
            if (await next.ExecuteScalarAsync() is not true)
                colliding.Add($"{table}.{column}");
        }

        colliding.Should().BeEmpty("the next generated id must be free");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
