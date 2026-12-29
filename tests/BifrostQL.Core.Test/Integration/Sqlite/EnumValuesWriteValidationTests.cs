using System.Text.Json;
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
using GraphQL.Types;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// <c>enum-values</c> is enforced on every write that metadata validation covers, not only
/// published. <c>_dbSchema</c> advertised the list as <c>enumValues</c> and
/// <c>@bifrostql/react</c> refused an unlisted value before sending it, but the GraphQL write
/// path stored whatever arrived. Each fact drives one write form through the real schema and
/// the real <see cref="ExtendedServerValidationTransformer"/> against SQLite, which enforces
/// nothing, so a missed refusal stores the value.
///
/// Also pins the <c>pattern-message</c> fallback to <c>title</c>: <c>_dbSchema</c> published the
/// title while the server refused with "&lt;field&gt; is invalid.".
/// </summary>
public sealed class EnumValuesWriteValidationTests : IAsyncLifetime
{
    private const string StatusRefusal = "status must be one of: open, closed, on hold.";
    private const string PriorityRefusal = "priority must be one of: 1, 2, 3.";

    private readonly string _connString =
        $"Data Source=enum_values_write_validation_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    // Entries carry stray spaces on purpose: the published and enforced lists both trim them.
    private static readonly string[] BaseRules =
    {
        "main.tickets.status { enum-values: open, closed ,on hold }",
        "main.tickets.priority { enum-values: 1,2,3 }",
        "main.tickets.code { pattern: [A-Z][A-Z][A-Z]; title: Three capital letters }",
        "main.tickets.weight { enum-values: 0.5, 1, 1.50 }",
        "main.tickets.grade { enum-values: 1, 2 }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await Exec("""
            CREATE TABLE tickets (
                id INTEGER PRIMARY KEY,
                status TEXT NULL,
                priority INTEGER NULL,
                code TEXT NULL,
                note TEXT NULL,
                weight DECIMAL NULL,
                grade TEXT NULL
            );
            INSERT INTO tickets(id, status, priority, note) VALUES (1, 'open', 1, 'seed');
            """);
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        return await cmd.ExecuteScalarAsync();
    }

    private async Task<IDbModel> LoadAsync(params string[] extraRules) =>
        await new DbModelLoader(new SqliteDbConnFactory(_connString),
            new MetadataLoader(BaseRules.Concat(extraRules).ToArray())).LoadAsync();

    private async Task<ExecutionResult> ExecuteAsync(IDbModel model, string document)
    {
        var schema = DbSchema.FromModel(model);
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new ExtendedServerValidationTransformer() },
        });
        await using var provider = services.BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = document;
            options.RequestServices = provider;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(_connString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

    private async Task<ExecutionResult> ExecuteAsync(string document, params string[] extraRules)
        => await ExecuteAsync(await LoadAsync(extraRules), document);

    private static string Messages(ExecutionResult result)
        => string.Join(" | ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>());

    private async Task<long> CountAsync(string where)
        => (long)(await ScalarAsync($"SELECT COUNT(*) FROM tickets WHERE {where}"))!;

    [Fact]
    public async Task Insert_UnlistedValue_IsRefused_AndNothingIsStored()
    {
        var result = await ExecuteAsync("mutation { tickets(insert: { status: \"bogus\", note: \"new\" }) }");

        Messages(result).Should().Be(StatusRefusal);
        (await CountAsync("note = 'new'")).Should().Be(0);
    }

    [Fact]
    public async Task Insert_ListedValue_IsStored()
    {
        // Control for every refusal here: the table and column accept a listed value,
        // including one whose declared entry had surrounding spaces.
        var result = await ExecuteAsync("mutation { tickets(insert: { status: \"on hold\", note: \"new\" }) }");

        result.Errors.Should().BeNullOrEmpty(Messages(result));
        (await ScalarAsync("SELECT status FROM tickets WHERE note = 'new'")).Should().Be("on hold");
    }

    [Fact]
    public async Task Insert_Null_OnANullableEnumColumn_IsStored()
    {
        var result = await ExecuteAsync("mutation { tickets(insert: { status: null, note: \"new\" }) }");

        result.Errors.Should().BeNullOrEmpty(Messages(result));
        (await CountAsync("note = 'new' AND status IS NULL")).Should().Be(1);
    }

    /// <summary>
    /// A blank string is a value the column stores, not a missing one: SQLite (like every
    /// engine) keeps <c>''</c> and <c>'  '</c> as written, and neither is in the list. Before,
    /// the blank-skips-the-rules gate that suits <c>pattern</c> and lengths let it past the list.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Insert_And_Update_BlankText_IsRefused_AndNothingIsStored(string blank)
    {
        var insert = await ExecuteAsync($"mutation {{ tickets(insert: {{ status: \"{blank}\", note: \"new\" }}) }}");
        Messages(insert).Should().Be(StatusRefusal);
        (await CountAsync("note = 'new'")).Should().Be(0);

        var update = await ExecuteAsync($"mutation {{ tickets(update: {{ id: 1, status: \"{blank}\" }}) }}");
        Messages(update).Should().Be(StatusRefusal);
        (await CountAsync("id = 1 AND status = 'open'")).Should().Be(1);
    }

    [Fact]
    public async Task Update_UnlistedValue_IsRefused_AndTheRowIsUnchanged()
    {
        var result = await ExecuteAsync("mutation { tickets(update: { id: 1, status: \"bogus\" }) }");

        Messages(result).Should().Be(StatusRefusal);
        (await ScalarAsync("SELECT status FROM tickets WHERE id = 1")).Should().Be("open");
    }

    [Fact]
    public async Task Upsert_UnlistedValue_IsRefused()
    {
        var result = await ExecuteAsync("mutation { tickets(upsert: { id: 1, status: \"bogus\" }) }");

        Messages(result).Should().Be(StatusRefusal);
        (await ScalarAsync("SELECT status FROM tickets WHERE id = 1")).Should().Be("open");
    }

    [Fact]
    public async Task IntegerColumn_UnlistedValue_IsRefused_ListedValueIsStored()
    {
        // A non-string column: the value arrives as an integer and is compared on its text.
        var refused = await ExecuteAsync("mutation { tickets(update: { id: 1, priority: 7 }) }");
        var stored = await ExecuteAsync("mutation { tickets(update: { id: 1, priority: 3 }) }");

        Messages(refused).Should().Be(PriorityRefusal);
        stored.Errors.Should().BeNullOrEmpty(Messages(stored));
        (await ScalarAsync("SELECT priority FROM tickets WHERE id = 1")).Should().Be(3L);
    }

    /// <summary>
    /// On a numeric column the list is a set of numbers: <c>1.0</c> is the listed <c>1</c> and
    /// <c>1.5</c> the listed <c>1.50</c>, which the column stores as the same value. Before, the
    /// value's text was compared, so a client sending <c>1.0</c> was refused. A text column
    /// still compares the text exactly: <c>"1.0"</c> is not the listed <c>"1"</c>.
    /// </summary>
    [Fact]
    public async Task NumericColumn_ComparesByValue_TextColumn_ComparesExactly()
    {
        var one = await ExecuteAsync("mutation { tickets(update: { id: 1, weight: 1.0 }) }");
        one.Errors.Should().BeNullOrEmpty(Messages(one));
        var oneAndAHalf = await ExecuteAsync("mutation { tickets(update: { id: 1, weight: 1.5 }) }");
        oneAndAHalf.Errors.Should().BeNullOrEmpty(Messages(oneAndAHalf));
        var half = await ExecuteAsync("mutation { tickets(update: { id: 1, weight: 0.50 }) }");
        half.Errors.Should().BeNullOrEmpty(Messages(half));
        (await CountAsync("id = 1 AND weight = 0.5")).Should().Be(1);

        var two = await ExecuteAsync("mutation { tickets(update: { id: 1, weight: 2 }) }");
        Messages(two).Should().Be("weight must be one of: 0.5, 1, 1.50.");

        var text = await ExecuteAsync("mutation { tickets(update: { id: 1, grade: \"1.0\" }) }");
        Messages(text).Should().Be("grade must be one of: 1, 2.");
        var listed = await ExecuteAsync("mutation { tickets(update: { id: 1, grade: \"1\" }) }");
        listed.Errors.Should().BeNullOrEmpty(Messages(listed));
    }

    [Fact]
    public async Task TwoRefusals_AreJoinedWithSemicolons_InColumnOrder()
    {
        var result = await ExecuteAsync("mutation { tickets(update: { id: 1, status: \"bogus\", priority: 9 }) }");

        Messages(result).Should().Be($"{StatusRefusal}; {PriorityRefusal}");
    }

    [Fact]
    public async Task Batch_UnlistedValue_IsRefused()
    {
        var result = await ExecuteAsync(
            "mutation { tickets_batch(actions: [{ insert: { status: \"closed\", note: \"new\" } }, { update: { id: 1, status: \"bogus\" } }]) }");

        Messages(result).Should().Contain(StatusRefusal);
        (await ScalarAsync("SELECT status FROM tickets WHERE id = 1")).Should().Be("open");
    }

    [Fact]
    public async Task Save_UnlistedValue_IsRefused()
    {
        var result = await ExecuteAsync("mutation { tickets(save: { id: 1, status: \"bogus\" }) }");

        Messages(result).Should().Contain(StatusRefusal);
        (await ScalarAsync("SELECT status FROM tickets WHERE id = 1")).Should().Be("open");
    }

    [Fact]
    public async Task Sync_UnlistedValue_IsRefused()
    {
        var result = await ExecuteAsync("mutation { tickets(sync: { status: \"bogus\", note: \"synced\" }) }");

        Messages(result).Should().Contain(StatusRefusal);
        (await CountAsync("note = 'synced'")).Should().Be(0);
    }

    [Fact]
    public async Task MutationIntentExecutor_UnlistedValue_IsRefused()
    {
        const string endpoint = "/graphql";
        var model = await LoadAsync();
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(endpoint, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["connFactory"] = new SqliteDbConnFactory(_connString),
        })));
        var executor = new MutationIntentExecutor(pathCache, new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new ExtendedServerValidationTransformer() },
        });

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "tickets",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["status"] = "bogus", ["note"] = "new" },
            UserContext = new Dictionary<string, object?>(),
            Endpoint = endpoint,
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>()).Which.Message.Should().Be(StatusRefusal);
        (await CountAsync("note = 'new'")).Should().Be(0);
    }

    [Theory]
    [InlineData("main.tickets.status { server-validation: off }")]
    [InlineData("main.tickets { server-validation: off }")]
    public async Task ServerValidationOff_StoresAnUnlistedValue(string optOut)
    {
        var result = await ExecuteAsync("mutation { tickets(update: { id: 1, status: \"bogus\" }) }", optOut);

        result.Errors.Should().BeNullOrEmpty(Messages(result));
        (await ScalarAsync("SELECT status FROM tickets WHERE id = 1")).Should().Be("bogus");
    }

    [Fact]
    public async Task PublishedEnumValues_AreExactlyTheEnforcedSet()
    {
        // One model, both seams: every value _dbSchema publishes is accepted by the write
        // path, and the refusal lists exactly the published values, in order.
        var model = await LoadAsync();
        var published = await PublishedColumnAsync(model, "status");
        var values = published.GetProperty("enumValues").EnumerateArray().Select(v => v.GetString()!).ToList();

        values.Should().Equal("open", "closed", "on hold");
        foreach (var value in values)
        {
            var accepted = await ExecuteAsync(model, $"mutation {{ tickets(update: {{ id: 1, status: \"{value}\" }}) }}");
            accepted.Errors.Should().BeNullOrEmpty($"{value}: {Messages(accepted)}");
        }
        var refused = await ExecuteAsync(model, "mutation { tickets(update: { id: 1, status: \"Open\" }) }");
        Messages(refused).Should().Be($"status must be one of: {string.Join(", ", values)}.");
    }

    [Fact]
    public async Task PatternWithTitleOnly_PublishedMessage_IsTheServersRefusal()
    {
        var model = await LoadAsync();
        var published = (await PublishedColumnAsync(model, "code")).GetProperty("patternMessage").GetString();

        var refused = await ExecuteAsync(model, "mutation { tickets(update: { id: 1, code: \"abc\" }) }");

        published.Should().Be("Three capital letters");
        Messages(refused).Should().Be(published);
    }

    private static async Task<JsonElement> PublishedColumnAsync(IDbModel model, string column)
    {
        var schema = DbSchema.FromModel(model);
        schema.Initialize();
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = "{ _dbSchema { graphQlName columns { graphQlName enumValues patternMessage } } }";
            options.Extensions = new Inputs(new Dictionary<string, object?> { ["model"] = model });
        });
        execution.Errors.Should().BeNullOrEmpty();
        using var doc = JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
        return doc.RootElement.GetProperty("data").GetProperty("_dbSchema").EnumerateArray()
            .First(t => t.GetProperty("graphQlName").GetString() == "tickets")
            .GetProperty("columns").EnumerateArray()
            .First(c => c.GetProperty("graphQlName").GetString() == column)
            .Clone();
    }
}
