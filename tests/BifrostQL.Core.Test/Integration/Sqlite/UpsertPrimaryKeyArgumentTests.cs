using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// <c>_primaryKey</c> on an <c>upsert</c> overrides the input's key columns for the
/// existence probe and the update branch. The insert branch used to re-read the raw
/// <c>upsert</c> input, so a row that did not exist yet was created under the INPUT's key,
/// not the one the probe looked for. Fixture: composite key <c>(region, code)</c> whose
/// input key and <c>_primaryKey</c> differ in both columns.
///
/// Revert-proof: restoring <c>InsertObject</c>'s raw-argument read on the upsert path
/// inserts <c>('eu', 1)</c> and leaves <c>('us', 7)</c> absent.
/// </summary>
public sealed class UpsertPrimaryKeyArgumentTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_upsert_pk_argument_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("DROP TABLE IF EXISTS stock");
        await Exec(
            """
            CREATE TABLE stock (
                region TEXT NOT NULL,
                code INTEGER NOT NULL,
                label TEXT NOT NULL,
                PRIMARY KEY (region, code)
            )
            """);
        await Exec("INSERT INTO stock(region, code, label) VALUES ('us', 8, 'existing')");

        var factory = new SqliteDbConnFactory(ConnString);
        _model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task Upsert_MissingRow_InsertsUnderPrimaryKeyArgument_NotTheInputKey()
    {
        var result = await ExecuteMutationAsync(
            "mutation { stock(upsert: { region: \"eu\", code: 1, label: \"fresh\" }, _primaryKey: [\"us\", \"7\"]) }");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT label FROM stock WHERE region = 'us' AND code = 7")).Should().Be("fresh",
            "the insert branch writes the key the existence probe looked for");
        (await ScalarAsync("SELECT COUNT(*) FROM stock WHERE region = 'eu' AND code = 1")).Should().Be("0",
            "the input's own key is overridden by _primaryKey, never inserted");
        (await ScalarAsync("SELECT COUNT(*) FROM stock")).Should().Be("2");
    }

    [Fact]
    public async Task Upsert_ExistingRow_UpdatesTheRowNamedByPrimaryKeyArgument()
    {
        // Control: the update branch already honoured _primaryKey; it must keep doing so.
        var result = await ExecuteMutationAsync(
            "mutation { stock(upsert: { region: \"eu\", code: 1, label: \"renamed\" }, _primaryKey: [\"us\", \"8\"]) }");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT label FROM stock WHERE region = 'us' AND code = 8")).Should().Be("renamed");
        (await ScalarAsync("SELECT COUNT(*) FROM stock")).Should().Be("1");
    }

    [Fact]
    public async Task Upsert_MissingRow_WithoutPrimaryKeyArgument_InsertsTheInputKey()
    {
        // Control: with no _primaryKey the input's key is the row's key.
        var result = await ExecuteMutationAsync(
            "mutation { stock(upsert: { region: \"eu\", code: 1, label: \"plain\" }) }");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT label FROM stock WHERE region = 'eu' AND code = 1")).Should().Be("plain");
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private async Task<ExecutionResult> ExecuteMutationAsync(string mutation)
    {
        var schema = DbSchema.FromModel(_model);
        var factory = new SqliteDbConnFactory(ConnString);

        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = Array.Empty<IMutationTransformer>(),
        });
        await using var provider = services.BuildServiceProvider();

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance),
            });
        });
    }
}
