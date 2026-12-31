using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A server started with a root key that does not open the stored data keys refuses every read and
/// write of a table with encrypted columns, with one answer that names nothing, and logs which key
/// failed. A table without encrypted columns needs no key and is served.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class WrongRootKeyTests : IAsyncLifetime
{
    private const string Answer =
        "The server's encryption keys are unavailable; an operator must correct them. The server log names the key.";

    private readonly string _connString = $"Data Source=bifrost_wrong_root_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly InMemoryDataEncryptionKeyStore _store = new();
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using (var ddl = new SqliteCommand(
            "CREATE TABLE secrets (id INTEGER PRIMARY KEY, ssn TEXT NULL, ssn_bidx TEXT NULL);" +
            "CREATE TABLE plain (id INTEGER PRIMARY KEY, name TEXT NOT NULL);" +
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, secret_id INTEGER NOT NULL REFERENCES secrets(id), body TEXT NOT NULL);" +
            "INSERT INTO plain VALUES (1, 'open');", _keepAlive))
            await ddl.ExecuteNonQueryAsync();
        _model = await new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(new[]
        {
            "main.secrets.ssn { encrypt: aes-256-gcm; key-ref: config:pii; unmask-role: compliance; blind-index: ssn_bidx }",
        })).LoadAsync();

        (await RunAsync("mutation { secrets(insert: { ssn: \"123-45-6789\" }) }", RightKey)).Should().NotContain("errors");
        await using var note = new SqliteCommand("INSERT INTO notes VALUES (1, 1, 'n')", _keepAlive);
        await note.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private const byte RightKey = 3;
    private const byte WrongKey = 4;

    /// <summary>The serialized reply of a fresh process whose root key is <paramref name="rootKey"/>.</summary>
    private async Task<string> RunAsync(string document, byte rootKey, EnvelopeKeyManager? manager = null)
    {
        manager ??= Manager(rootKey);
        var schema = DbSchema.FromModel(_model);
        var filters = new FilterTransformersWrap { Transformers = new IFilterTransformer[] { new EncryptedColumnReadGuard() } };
        var services = new ServiceCollection();
        services.AddSingleton(manager);
        services.AddSingleton<IFilterTransformers>(filters);
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new EncryptOnWriteMutationTransformer() },
        });
        await using var provider = services.BuildServiceProvider();

        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = document;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?> { ["roles"] = new[] { "compliance" } };
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(_connString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, new QueryTransformerService(filters, manager)),
            });
        });
        return new GraphQLSerializer().Serialize(result);
    }

    private EnvelopeKeyManager Manager(byte rootKey)
        => new(new ConfigRootKeyProvider(Enumerable.Repeat(rootKey, FieldCipher.KeySize).ToArray()), _store);

    [Fact]
    public async Task ATableWithoutEncryptedColumns_IsServed()
    {
        var reply = await RunAsync("{ plain { data { name } } }", WrongKey);

        reply.Should().NotContain("errors").And.Contain("open");
    }

    [Theory]
    [InlineData("{ secrets { data { ssn } } }")]
    [InlineData("{ secrets { data { id } } }")]
    [InlineData("{ secrets(filter: { ssn: { _eq: \"123-45-6789\" } }) { data { id } } }")]
    [InlineData("{ notes { data { body secrets { ssn } } } }")]
    [InlineData("mutation { secrets(insert: { ssn: \"987-65-4321\" }) }")]
    public async Task ATableWithEncryptedColumns_IsRefusedWithOneAnswer_AndTheLogNamesTheKey(string document)
    {
        (await RunAsync(document, RightKey)).Should().NotContain("errors", "control: the right root key serves it");
        using var log = new ErrorSinkCapture();

        var reply = await RunAsync(document, WrongKey);

        AssertRefused(reply);
        reply.Should().NotContain("AUTHENTICATION_TAG_MISMATCH").And.NotContain("DATABASE_ERROR").And.NotContain("config:pii");
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain("The root key does not open").And.Contain("'config:pii' version 1");
    }

    private static void AssertRefused(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        var error = doc.RootElement.GetProperty("errors").EnumerateArray().Should().ContainSingle().Which;
        error.GetProperty("message").GetString().Should().Be(Answer);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("BIFROST_EXECUTION_ERROR");
    }

    [Fact]
    public async Task RepeatedRequests_AreRefusedAlike_AndLoggedOnce()
    {
        using var log = new ErrorSinkCapture();
        var manager = Manager(WrongKey);
        for (var i = 0; i < 3; i++)
            AssertRefused(await RunAsync("{ secrets { data { ssn } } }", WrongKey, manager));

        log.Entries.Count(e => e.Level == LogLevel.Error).Should().Be(1);
    }
}
