using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using BifrostQL.Tool.Commands;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Tool.Test;

/// <summary>
/// <c>bifrost watch</c> failed every poll on SQL Server (<c>Invalid column name 'TABLE_TYPE'</c>)
/// and opened every connection string with the SQL Server driver, so it watched no other engine.
/// Each engine's poll now reads the schema and changes when a table, column or view does.
/// </summary>
public sealed class WatchSchemaHashTests
{
    public WatchSchemaHashTests()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    [Theory]
    [InlineData(TestEngine.SqlServer)]
    [InlineData(TestEngine.Postgres)]
    [InlineData(TestEngine.MySql)]
    public async Task Hash_is_stable_and_changes_with_the_schema(TestEngine engine)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var db = await TestDatabases.CreateAsync(engine, "watch");
        await AssertWatchesAsync(db.ConnectionString, db.CreateConnection);
    }

    [Fact]
    public async Task Hash_is_stable_and_changes_with_a_sqlite_schema()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-watch-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Pooling=False";
        try
        {
            await AssertWatchesAsync(connectionString, () => new SqliteConnection(connectionString));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task AssertWatchesAsync(string connectionString, Func<DbConnection> connect)
    {
        async Task ExecuteAsync(string sql)
        {
            await using var connection = connect();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        await ExecuteAsync("CREATE TABLE parents (id INT PRIMARY KEY)");
        await ExecuteAsync("CREATE TABLE children (id INT PRIMARY KEY, parent_id INT NOT NULL, FOREIGN KEY (parent_id) REFERENCES parents(id))");

        var first = await WatchCommand.GetSchemaHashAsync(connectionString);
        (await WatchCommand.GetSchemaHashAsync(connectionString)).Should().Be(first, "nothing changed");

        await ExecuteAsync("ALTER TABLE children ADD note VARCHAR(20) NULL");
        var withColumn = await WatchCommand.GetSchemaHashAsync(connectionString);
        withColumn.Should().NotBe(first, "a column was added");

        await ExecuteAsync("CREATE VIEW child_ids AS SELECT id FROM children");
        var withView = await WatchCommand.GetSchemaHashAsync(connectionString);
        withView.Should().NotBe(withColumn, "the server serves views");

        await ExecuteAsync("CREATE INDEX ix_children_note ON children (note)");
        (await WatchCommand.GetSchemaHashAsync(connectionString)).Should().NotBe(withView, "an index was added");
    }
}
