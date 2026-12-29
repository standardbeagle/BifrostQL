using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Integration.Test.DatabaseEnumeration;

/// <summary>
/// Integration tests for IDbConnFactory.ListDatabasesAsync().
/// Tests against live PostgreSQL and MySQL Docker containers.
/// Skips gracefully when containers are not available.
/// </summary>
public sealed class PostgresListDatabasesTests
{
    private static string? ConnString => TestDatabases.MasterConnectionString(TestEngine.Postgres);

    [Fact]
    public async Task ListDatabasesAsync_ReturnsNonEmptyList()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_POSTGRES not set");
        var factory = new PostgresDbConnFactory(ConnString!);
        var databases = await factory.ListDatabasesAsync();
        databases.Should().NotBeEmpty("a PostgreSQL server always has at least the 'postgres' database");
    }

    [Fact]
    public async Task ListDatabasesAsync_ContainsPostgresSystemDb()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_POSTGRES not set");
        var factory = new PostgresDbConnFactory(ConnString!);
        var databases = await factory.ListDatabasesAsync();
        databases.Should().Contain("postgres");
    }

    [Fact]
    public async Task ListDatabasesAsync_ExcludesTemplates()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_POSTGRES not set");
        var factory = new PostgresDbConnFactory(ConnString!);
        var databases = await factory.ListDatabasesAsync();
        databases.Should().NotContain("template0");
        databases.Should().NotContain("template1");
    }

    [Fact]
    public async Task ListDatabasesAsync_ResultIsSorted()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_POSTGRES not set");
        var factory = new PostgresDbConnFactory(ConnString!);
        var databases = await factory.ListDatabasesAsync();
        databases.Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task ListDatabasesAsync_CreatedDbAppearsInList()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_POSTGRES not set");
        var factory = new PostgresDbConnFactory(ConnString!);
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "enum_test");

        var databases = await factory.ListDatabasesAsync();
        databases.Should().Contain(db.Name);
    }
}

public sealed class MySqlListDatabasesTests
{
    private static string? ConnString => TestDatabases.MasterConnectionString(TestEngine.MySql);

    [Fact]
    public async Task ListDatabasesAsync_ReturnsNonEmptyList()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_MYSQL not set");
        var factory = new MySqlDbConnFactory(ConnString!);
        var databases = await factory.ListDatabasesAsync();
        databases.Should().NotBeEmpty("a MySQL server always has system schemas");
    }

    [Fact]
    public async Task ListDatabasesAsync_ContainsInformationSchema()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_MYSQL not set");
        var factory = new MySqlDbConnFactory(ConnString!);
        var databases = await factory.ListDatabasesAsync();
        databases.Should().Contain("information_schema");
    }

    [Fact]
    public async Task ListDatabasesAsync_ResultIsSorted()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_MYSQL not set");
        var factory = new MySqlDbConnFactory(ConnString!);
        var databases = await factory.ListDatabasesAsync();
        databases.Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task ListDatabasesAsync_CreatedDbAppearsInList()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(ConnString), "BIFROST_TEST_MYSQL not set");
        var factory = new MySqlDbConnFactory(ConnString!);
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "enum_test");

        var databases = await factory.ListDatabasesAsync();
        databases.Should().Contain(db.Name);
    }
}

public sealed class SqliteListDatabasesTests
{
    [Fact]
    public async Task ListDatabasesAsync_ReturnsEmptyArray()
    {
        IDbConnFactory factory = new SqliteDbConnFactory("Data Source=:memory:");
        var databases = await factory.ListDatabasesAsync();
        databases.Should().BeEmpty("SQLite does not support database enumeration");
    }
}
