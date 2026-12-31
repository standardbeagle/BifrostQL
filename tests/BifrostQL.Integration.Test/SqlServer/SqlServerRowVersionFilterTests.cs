using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.FullIntegration;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using GraphQL.SystemTextJson;

namespace BifrostQL.Integration.Test.SqlServer;

/// <summary>
/// A <c>rowversion</c> reads as base64, so a client filters by that text. The filter bound the
/// text itself, and SQL Server converts no text to <c>rowversion</c>: "Implicit conversion from
/// data type nvarchar to timestamp is not allowed." The type museum could not show it, because a
/// row version has no value known before the insert.
/// </summary>
[Collection("SqlServerRowVersionFilter")]
public sealed class SqlServerRowVersionFilterTests : FullIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.SqlServer))
            return;

        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "rowversion_filter");
        await base.InitializeAsync(new SqlServerDbConnFactory(_db.ConnectionString),
            conn => ExecAsync(conn, "CREATE TABLE stamped (id INT PRIMARY KEY, stamp ROWVERSION);"),
            async conn =>
            {
                foreach (var id in new[] { 1, 2, 3 })
                    await ExecAsync(conn, $"INSERT INTO stamped (id) VALUES ({id});");
            });
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Theory]
    [InlineData("_eq: \"S2\"", 2)]
    [InlineData("_neq: \"S2\"", 1, 3)]
    [InlineData("_in: [\"S1\", \"S3\"]", 1, 3)]
    [InlineData("_gt: \"S1\"", 2, 3)]
    [InlineData("_between: [\"S1\", \"S2\"]", 1, 2)]
    public async Task AFilterOnARowVersion_ComparesTheBytesItsBase64Names(string filter, params int[] expected)
    {
        Assert.SkipWhen(_db is null, "BIFROST_TEST_SQLSERVER not set");
        var stamps = (await RowsAsync("{ stamped(sort: [id_asc]) { data { id stamp } } }"))
            .ToDictionary(r => r.GetProperty("id").GetInt32(), r => r.GetProperty("stamp").GetString());
        foreach (var (id, stamp) in stamps)
            filter = filter.Replace($"S{id}", stamp);

        var rows = await RowsAsync($$"""{ stamped(filter: { stamp: { {{filter}} } }, sort: [id_asc]) { data { id } } }""");

        rows.Select(r => r.GetProperty("id").GetInt32()).Should().Equal(expected);
    }

    private async Task<List<JsonElement>> RowsAsync(string query)
    {
        var result = await ExecuteQueryAsync(query);
        var json = JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement;
        json.TryGetProperty("errors", out var errors).Should().BeFalse(
            $"{query} must succeed: {errors} {result.Errors?.FirstOrDefault()?.InnerException}");
        return json.GetProperty("data").GetProperty("stamped").GetProperty("data").EnumerateArray().ToList();
    }

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
