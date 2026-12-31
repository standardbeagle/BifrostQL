using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test;

/// <summary>
/// What <c>LEN</c> and <c>BYTE_LEN</c> answer on each live engine. The contract is <c>LEN</c> of a
/// text in characters and <c>BYTE_LEN</c> of a binary value in bytes. MySQL's <c>LENGTH</c> counts
/// bytes for both, so <c>LEN('José')</c> answered 5 there.
/// <para>
/// <c>BYTE_LEN</c> of a text is outside the contract and differs per engine, and so does
/// <c>LEN</c> of a text that ends in spaces; both are recorded here as what the engines do.
/// </para>
/// </summary>
public sealed class ComputedLengthFunctionTests
{
    private const string Computed =
        "chars:Int:LEN(name);bytes:Int:BYTE_LEN(data);padded_chars:Int:LEN(padded);name_bytes:Int:BYTE_LEN(name)";

    [Fact]
    public async Task SqlServer()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "length functions");
        await AssertLengths(new BifrostQL.SqlServer.SqlServerDbConnFactory(db.ConnectionString),
            "NVARCHAR(20)", "VARBINARY(20)", "N'José'", "0xC3A9FF", paddedCharacters: 2, nameBytes: 8);
    }

    [Fact]
    public async Task Postgres()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "length functions");
        await AssertLengths(new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString),
            "VARCHAR(20)", "BYTEA", "'José'", @"'\xC3A9FF'", paddedCharacters: 4, nameBytes: 4);
    }

    [Fact]
    public async Task MySql()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "length functions");
        await AssertLengths(new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString),
            "VARCHAR(20) CHARACTER SET utf8mb4", "BLOB", "'José'", "X'C3A9FF'", paddedCharacters: 4, nameBytes: 5);
    }

    [Fact]
    public async Task Sqlite()
    {
        var connectionString = $"Data Source=bifrost_len_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        await AssertLengths(new BifrostQL.Sqlite.SqliteDbConnFactory(connectionString),
            "TEXT", "BLOB", "'José'", "X'C3A9FF'", paddedCharacters: 4, nameBytes: 4);
    }

    /// <param name="factory">The engine under test.</param>
    /// <param name="textType">Its text column type.</param>
    /// <param name="binaryType">Its binary column type.</param>
    /// <param name="name">A literal of four characters, one of them two bytes in UTF-8.</param>
    /// <param name="data">A literal of three bytes that is no valid UTF-8 text.</param>
    /// <param name="paddedCharacters"><c>LEN</c> of <c>'ab'</c> and two spaces.</param>
    /// <param name="nameBytes"><c>BYTE_LEN</c> of <paramref name="name"/>.</param>
    private static async Task AssertLengths(IDbConnFactory factory, string textType, string binaryType,
        string name, string data, int paddedCharacters, int nameBytes)
    {
        await Exec(factory, $"CREATE TABLE people (id INT PRIMARY KEY, name {textType}, padded {textType}, data {binaryType})");
        await Exec(factory, $"INSERT INTO people (id, name, padded, data) VALUES (1, {name}, 'ab  ', {data})");
        var model = await new DbModelLoader(factory,
            new MetadataLoader(new[] { $"*.people {{ computed-expr: `{Computed}` }}" })).LoadAsync();
        var schema = DbSchema.FromModel(model);
        var transformers = new QueryTransformerService(new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() });

        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "{ people { data { chars bytes padded_chars name_bytes } } }";
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, transformers),
            });
        });

        result.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        var row = doc.RootElement.GetProperty("data").GetProperty("people").GetProperty("data")[0];
        new[] { "chars", "bytes", "padded_chars", "name_bytes" }.Select(f => (f, row.GetProperty(f).GetInt32()))
            .Should().Equal(("chars", 4), ("bytes", 3), ("padded_chars", paddedCharacters), ("name_bytes", nameBytes));
    }

    private static async Task Exec(IDbConnFactory factory, string sql)
    {
        await using var connection = factory.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
