using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.FullIntegration;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using GraphQL.SystemTextJson;
using Microsoft.Data.SqlClient;

namespace BifrostQL.Integration.Test.SqlServer;

/// <summary>
/// A binary column reads as base64, so a client writes it back as base64. The write bound the
/// base64 text itself, and SQL Server refused it ("Implicit conversion from data type nvarchar
/// to varbinary is not allowed"), so no binary or varbinary value could be written through
/// GraphQL. Found by the TypeMuseum scenario.
/// </summary>
[Collection("SqlServerBinaryWrite")]
public sealed class SqlServerBinaryWriteTests : FullIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.SqlServer))
            return;

        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "binary_write");
        await base.InitializeAsync(new SqlServerDbConnFactory(_db.ConnectionString), conn => ExecAsync(conn, """
            CREATE TABLE exhibits (id INT PRIMARY KEY, pair BINARY(2) NULL, blob VARBINARY(MAX) NULL, name NVARCHAR(20) NULL);
            """), conn => ExecAsync(conn, "INSERT INTO exhibits (id, name) VALUES (2, N'later');"));
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Fact]
    public async Task Base64Input_StoresTheBytesItNames_OnInsertAndUpdate()
    {
        Assert.SkipWhen(_db is null, "BIFROST_TEST_SQLSERVER not set");

        // Every byte value, and a two-byte pair with a zero byte, as the reads would spell them.
        var everyByte = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        await MutateAsync($$"""mutation { exhibits(insert: { id: 1, pair: "AP8=", blob: "{{Convert.ToBase64String(everyByte)}}", name: "first" }) }""");
        await MutateAsync("""mutation { exhibits(update: { id: 2, pair: "3q0=", blob: "" }) }""");

        var stored = await StoredAsync();
        stored[1].Pair.Should().Equal(0x00, 0xFF);
        stored[1].Blob.Should().Equal(everyByte);
        stored[2].Pair.Should().Equal(0xDE, 0xAD);
        stored[2].Blob.Should().BeEmpty();

        // Read back through GraphQL: the same base64 the write sent.
        var json = await QueryAsync("{ exhibits(sort: [id_asc]) { data { id pair blob } } }");
        var rows = json.GetProperty("data").GetProperty("exhibits").GetProperty("data").EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("pair").GetString()).Should().Equal("AP8=", "3q0=");
        rows[0].GetProperty("blob").GetString().Should().Be(Convert.ToBase64String(everyByte));
    }

    /// <summary>
    /// A NULL binds as an untyped DBNull, which SqlClient sends as nvarchar, and SQL Server has
    /// no implicit nvarchar to binary conversion even for NULL: the write failed DATABASE_ERROR
    /// ("Implicit conversion from data type nvarchar to binary is not allowed").
    /// </summary>
    [Fact]
    public async Task NullInput_ClearsABinaryColumn_OnInsertAndUpdate()
    {
        Assert.SkipWhen(_db is null, "BIFROST_TEST_SQLSERVER not set");

        await MutateAsync("""mutation { exhibits(insert: { id: 3, pair: null, blob: null, name: "none" }) }""");
        await MutateAsync("""mutation { exhibits(update: { id: 2, pair: "3q0=", blob: "AQ==" }) }""");
        (await StoredAsync())[2].Pair.Should().Equal(0xDE, 0xAD); // control: the row held bytes
        await MutateAsync("""mutation { exhibits(update: { id: 2, pair: null, blob: null }) }""");

        var stored = await StoredAsync();
        stored[3].Should().Be(((byte[]?)null, (byte[]?)null));
        stored[2].Should().Be(((byte[]?)null, (byte[]?)null));
    }

    private async Task MutateAsync(string mutation)
    {
        var json = await QueryAsync(mutation);
        json.TryGetProperty("errors", out var errors).Should().BeFalse($"{mutation} must succeed: {errors}");
    }

    private async Task<JsonElement> QueryAsync(string query)
        => JsonDocument.Parse(new GraphQLSerializer().Serialize(await ExecuteQueryAsync(query))).RootElement;

    private async Task<Dictionary<int, (byte[]? Pair, byte[]? Blob)>> StoredAsync()
    {
        await using var conn = new SqlConnection(_db!.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT id, pair, blob FROM exhibits", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new Dictionary<int, (byte[]?, byte[]?)>();
        while (await reader.ReadAsync())
            rows[reader.GetInt32(0)] = (reader.IsDBNull(1) ? null : (byte[])reader[1], reader.IsDBNull(2) ? null : (byte[])reader[2]);
        return rows;
    }

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
