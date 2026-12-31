using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// An explicit null for a NOT NULL column answers "&lt;field&gt; is required.", with no rule
/// declared. It reached the database and answered DATABASE_ERROR. A column the database or a
/// module fills over the null keeps its own answer.
/// </summary>
public sealed class NotNullWriteValidationTests : IAsyncLifetime
{
    private readonly string _connString =
        $"Data Source=not_null_write_validation_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await ScalarAsync("""
            CREATE TABLE items (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'new',
                note TEXT NULL,
                changed_at DATETIME NOT NULL
            );
            INSERT INTO items(id, name, note, changed_at) VALUES (1, 'seed', 'n', '2020-01-01');
            """);
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Theory]
    [InlineData("update: { id: 1, name: null }", "name is required.")]
    [InlineData("upsert: { id: 1, name: \"x\", status: null, changed_at: \"2026-01-01\" }", "status is required.")]
    [InlineData("update: { id: 1, status: null }", "status is required.")]
    [InlineData("insert: { name: \"x\", status: null, changed_at: \"2026-01-01\" }", "status is required.")]
    public async Task NullForANotNullColumn_IsRequired_AndNothingIsWritten(string write, string message)
    {
        var result = await WriteAsync(write);

        var error = result.Errors.Should().ContainSingle().Which;
        error.Message.Should().Be(message);
        error.InnerException.Should().BeOfType<BifrostExecutionError>()
            .Which.ErrorCode.Should().BeNull("a declared 'required' refusal carries no code of its own either");
        (await ScalarAsync("SELECT count(*) || ':' || min(name) || ':' || min(status) FROM items")).Should().Be("1:seed:new");
    }

    [Fact]
    public async Task Null_BesideARequiredRule_IsReportedOnce()
    {
        var result = await WriteAsync("update: { id: 1, name: null }", "main.items.name { required: true }");

        result.Errors.Should().ContainSingle().Which.Message.Should().Be("name is required.");
    }

    [Fact]
    public async Task NullForANullableColumn_IsStored()
    {
        var result = await WriteAsync("update: { id: 1, note: null }");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT note IS NULL FROM items")).Should().Be(1L);
    }

    [Fact]
    public async Task NullForAStampedColumn_IsReplacedByTheStamp()
    {
        var result = await WriteAsync("update: { id: 1, name: \"x\", changed_at: null }", "main.items.changed_at { populate: updated-on }");

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT name FROM items")).Should().Be("x");
    }

    [Theory]
    [InlineData("main.items { server-validation: off }")]
    [InlineData("main.items.name { server-validation: off }")]
    public async Task ValidationOff_LeavesTheNullToTheDatabase(string rule)
    {
        var result = await WriteAsync("update: { id: 1, name: null }", rule);

        result.Errors.Should().ContainSingle().Which.Message.Should().NotContain("is required");
    }

    private async Task<ExecutionResult> WriteAsync(string write, params string[] rules)
    {
        var model = await new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(rules)).LoadAsync();
        var schema = DbSchema.FromModel(model);
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new AuditMutationTransformer(), new ExtendedServerValidationTransformer() },
        });
        await using var provider = services.BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"mutation {{ items({write}) }}";
            options.RequestServices = provider;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(_connString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        return await cmd.ExecuteScalarAsync();
    }
}
