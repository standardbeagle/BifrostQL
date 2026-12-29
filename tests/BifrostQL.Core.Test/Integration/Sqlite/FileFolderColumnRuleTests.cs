using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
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
/// A <c>file-folder</c> column reads every column its folder template names, listed in
/// <c>depends</c> or not: it follows their column rules and loads them for the template.
/// </summary>
public sealed class FileFolderColumnRuleTests : IAsyncLifetime
{
    private readonly string _connectionString = $"Data Source=bifrost_folder_rules_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly string _bucketDir = Path.Join(Path.GetTempPath(), $"bifrost-folder-rules-{Guid.NewGuid():N}");
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        Directory.CreateDirectory(Path.Join(_bucketDir, "alpha"));
        await File.WriteAllTextAsync(Path.Join(_bucketDir, "alpha", "plan.txt"), "plan");
        await using var cmd = new SqliteCommand(
            """
            CREATE TABLE projects (id INTEGER PRIMARY KEY, code TEXT NOT NULL, label TEXT NOT NULL);
            INSERT INTO projects VALUES (1, 'alpha', 'alpha');
            """, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _keepAlive.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_bucketDir))
            Directory.Delete(_bucketDir, recursive: true);
    }

    private async Task<string> QueryAsync(string template, string depends, string fields, string role)
    {
        var connFactory = new SqliteDbConnFactory(_connectionString);
        var model = await new DbModelLoader(connFactory, new MetadataLoader(new[]
        {
            "main.projects { policy-actions: read; policy-read-deny: code; policy-read-deny-roles: contractor; deny-mode: null }",
        })).LoadAsync();
        model.GetTableFromDbName("projects").Metadata[MetadataKeys.FileStorage.Folder] =
            $"assets:JSON:local:folder={template}{depends},bucket={_bucketDir}";
        var schema = DbSchema.FromModel(model);
        var filters = new FilterTransformersWrap { Transformers = new IFilterTransformer[] { new PolicyFilterTransformer() } };
        await using var services = new ServiceCollection()
            .AddSingleton<IFilterTransformers>(filters)
            .AddSingleton<IComputedColumnProviders>(
                new ComputedColumnProviders(new IComputedColumnProvider[] { new LocalFileFolderComputedColumnProvider() }))
            .BuildServiceProvider();

        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"{{ projects {{ data {{ {fields} }} }} }}";
            options.RequestServices = services;
            options.UserContext = new Dictionary<string, object?> { ["user_id"] = "u1", ["roles"] = new[] { role } };
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = connFactory,
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, new QueryTransformerService(filters)),
            });
        });
        return new GraphQLSerializer().Serialize(result);
    }

    [Theory]
    [InlineData(",depends=id")]
    [InlineData(",depends=id,code")]
    [InlineData("")]
    public async Task A_folder_named_by_a_masked_column_answers_null(string depends)
        => (await QueryAsync("{code}", depends, "id code assets", "contractor"))
            .Should().Contain("\"assets\":null").And.Contain("\"code\":null").And.NotContain("plan.txt");

    [Theory]
    [InlineData(",depends=id")]
    [InlineData(",depends=id,code")]
    [InlineData("")]
    public async Task A_caller_who_may_read_the_column_gets_the_folder_without_selecting_it(string depends)
        => (await QueryAsync("{code}", depends, "id assets", "staff")).Should().Contain("alpha/plan.txt");

    [Fact]
    public async Task An_alias_never_fills_the_template()
        => (await QueryAsync("{unknown}", ",depends=id", "id unknown: label assets", "staff"))
            .Should().NotContain("alpha/plan.txt");
}
