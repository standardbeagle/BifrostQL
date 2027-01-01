using System.Data.Common;
using BifrostQL.Core.Resolvers;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using MySqlConnector;

namespace BifrostQL.Integration.Test;

/// <summary>
/// What <c>_search</c> meets on a table nobody indexed: the engine's own error number, which
/// answers with a message saying so instead of the generic database error. Real drivers, so the
/// numbers are the engines' and not a fake's.
/// </summary>
public sealed class MissingFullTextIndexClassificationTests
{
    private const string Expected =
        "The database has no full-text index on the columns this search reads. An operator has to create one.";

    private static async Task ShouldSayTheIndexIsMissing(DbConnection connection, string create, string search)
    {
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = create;
            await setup.ExecuteNonQueryAsync();
        }
        await using var command = connection.CreateCommand();
        command.CommandText = search;
        var act = async () => await command.ExecuteScalarAsync();
        var driver = (await act.Should().ThrowAsync<DbException>()).Which;

        var error = BifrostExecutionError.FromDatabaseException(driver);

        error.Message.Should().Be(Expected);
        error.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
    }

    [Fact]
    public async Task SqlServer()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "full-text index");
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await ShouldSayTheIndexIsMissing(connection,
            "CREATE TABLE articles (id INT PRIMARY KEY, title NVARCHAR(100))",
            "SELECT id FROM articles WHERE CONTAINS((title), '\"fox\"')");
    }

    [Fact]
    public async Task MySql()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "full-text index");
        await using var connection = new MySqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        await ShouldSayTheIndexIsMissing(connection,
            "CREATE TABLE articles (id INT PRIMARY KEY, title VARCHAR(100))",
            "SELECT id FROM articles WHERE MATCH(title) AGAINST('\"fox\"' IN BOOLEAN MODE)");
    }
}
