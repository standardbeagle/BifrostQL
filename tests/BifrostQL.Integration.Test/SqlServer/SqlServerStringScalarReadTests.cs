using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.FullIntegration;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using GraphQL.SystemTextJson;

namespace BifrostQL.Integration.Test.SqlServer;

/// <summary>
/// SQL Server <c>date</c> and <c>uniqueidentifier</c> columns are GraphQL <c>String</c>, but
/// SqlClient hands back a <see cref="DateTime"/> and a <see cref="Guid"/>. The String scalar
/// refuses any non-string value, so every row read failed with "Error trying to resolve field".
/// Found by the TypeMuseum scenario.
/// </summary>
[Collection("SqlServerStringScalarRead")]
public sealed class SqlServerStringScalarReadTests : FullIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.SqlServer))
            return;

        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "string_scalar");
        await base.InitializeAsync(new SqlServerDbConnFactory(_db.ConnectionString), conn => ExecAsync(conn, """
            CREATE TABLE exhibits (id INT PRIMARY KEY, opened DATE NULL, tag UNIQUEIDENTIFIER NULL, name NVARCHAR(20) NULL);
            """), conn => ExecAsync(conn, """
            INSERT INTO exhibits VALUES
              (1, '0001-01-01', '00000000-0000-0000-0000-000000000000', N'min'),
              (2, '2024-02-29', '0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0', N'leap'),
              (3, NULL, NULL, N'none');
            """));
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Fact]
    public async Task DateAndUniqueIdentifier_ReadAsTheirCanonicalText()
    {
        Assert.SkipWhen(_db is null, "BIFROST_TEST_SQLSERVER not set");

        var result = await ExecuteQueryAsync("{ exhibits(sort: [id_asc]) { data { id opened tag name } } }");
        var json = JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement;

        json.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());
        var rows = json.GetProperty("data").GetProperty("exhibits").GetProperty("data").EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("opened").ValueKind == JsonValueKind.Null ? null : r.GetProperty("opened").GetString())
            .Should().Equal("0001-01-01", "2024-02-29", null);
        rows.Select(r => r.GetProperty("tag").ValueKind == JsonValueKind.Null ? null : r.GetProperty("tag").GetString())
            .Should().Equal("00000000-0000-0000-0000-000000000000", "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", null);
        // Control: a native string column reads unchanged beside them.
        rows.Select(r => r.GetProperty("name").GetString()).Should().Equal("min", "leap", "none");
    }

    [Fact]
    public async Task DateAndUniqueIdentifierGroupKeys_AnswerTheTextARowReadGives()
    {
        Assert.SkipWhen(_db is null, "BIFROST_TEST_SQLSERVER not set");

        // A group row answered a uniqueidentifier key as null with "Error trying to resolve field
        // 'tag'." while its sums were answered: the key reached the String scalar as a Guid.
        var result = await ExecuteQueryAsync(
            "{ exhibitsAggregate(groupBy: [tag, opened], orderBy: [{ measure: sum, column: id, direction: asc }]) { tag opened _sum { id } } }");
        var json = JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement;

        json.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());
        json.GetProperty("data").GetRawText().Should().Be(
            "{\"exhibitsAggregate\":[" +
            "{\"tag\":\"00000000-0000-0000-0000-000000000000\",\"opened\":\"0001-01-01\",\"_sum\":{\"id\":1}}," +
            "{\"tag\":\"0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0\",\"opened\":\"2024-02-29\",\"_sum\":{\"id\":2}}," +
            "{\"tag\":null,\"opened\":null,\"_sum\":{\"id\":3}}]}");
    }

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
