using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.QueryModel.TestFixtures;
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
/// <c>write-requires-message</c>: a write refused only because the caller holds none of a
/// column's <c>write-requires</c> grants answers the column's sentence, with the same
/// <c>ACCESS_DENIED</c>, on the single, batch and operation-id replay paths. Any other refusal
/// keeps the generic sentence, and which writes are refused does not change.
/// </summary>
public sealed class WriteRequiresMessageTests : IAsyncLifetime
{
    private const string Sentence =
        "You can't assign profiles. Leave the profile out (a new person is a Member), or ask an Administrator to set it.";
    private const string Generic = "The mutation writes a field that is not permitted by authorization policy.";

    private readonly string _connString = $"Data Source=write_requires_message_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private static readonly string[] Rules =
    {
        "main.people { policy-actions: read,create,update }",
        "main.people.profile_id { write-requires: people.permissions; write-requires-message: " + Sentence + " }",
        "main.people.cost_rate { write-requires: rates.manage }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            "CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL, profile_id INTEGER NULL, cost_rate REAL NULL); " +
            "INSERT INTO people (id, name, profile_id) VALUES (1, 'ada', 7);", _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task AnInvitationNamingAProfile_IsRefusedWithTheSentence_AndNothingIsWritten()
    {
        var result = await Mutate("mutation { people(insert: { name: \"bo\", profile_id: 1 }) }", "people.admin");

        Single(result).Message.Should().Be(Sentence);
        Single(result).Code.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await Count("name = 'bo'")).Should().Be(0);
    }

    [Fact]
    public async Task AChangeOfProfile_IsRefusedWithTheSentence_AndTheRowIsUnchanged()
    {
        var result = await Mutate("mutation { people(update: { id: 1, profile_id: 9 }) }", "people.admin");

        Single(result).Message.Should().Be(Sentence);
        (await Count("id = 1 AND profile_id = 7")).Should().Be(1);
    }

    [Fact]
    public async Task ABatch_IsRefusedWithTheSentence()
    {
        var result = await Mutate(
            "mutation { people_batch(actions: [{ insert: { name: \"cy\" } }, { update: { id: 1, profile_id: 9 } }]) }",
            "people.admin");

        Single(result).Message.Should().Be(Sentence);
        (await Count("name = 'cy'")).Should().Be(0);
    }

    [Fact]
    public async Task LeavingTheProfileOut_OrHoldingTheGrant_IsAllowed()
    {
        (await Mutate("mutation { people(insert: { name: \"di\" }) }", "people.admin")).Errors.Should().BeNullOrEmpty();
        (await Mutate("mutation { people(update: { id: 1, profile_id: 9 }) }", "people.permissions")).Errors.Should().BeNullOrEmpty();
        (await Count("name = 'di'")).Should().Be(1);
        (await Count("id = 1 AND profile_id = 9")).Should().Be(1);
    }

    [Fact]
    public async Task AColumnWithoutASentence_KeepsTheGenericRefusal()
    {
        Single(await Mutate("mutation { people(update: { id: 1, cost_rate: 1.5 }) }", "people.admin")).Message.Should().Be(Generic);
    }

    [Fact]
    public async Task AWriteAlsoRefusedForAnotherColumn_KeepsTheGenericRefusal()
    {
        // The sentence says "leave the profile out"; that would not be enough here.
        Single(await Mutate("mutation { people(update: { id: 1, profile_id: 9, cost_rate: 1.5 }) }", "people.admin"))
            .Message.Should().Be(Generic);
        Single(await Mutate("mutation { people(update: { id: 1, cost_rate: 1.5, profile_id: 9 }) }", "people.admin"))
            .Message.Should().Be(Generic);
    }

    [Fact]
    public void AColumnAlsoOnTheDenyList_KeepsTheGenericRefusal()
    {
        var model = Model(t => t.WithMetadata(MetadataKeys.Policy.WriteDeny, "profile_id"));

        Refusal(model, "people.admin").Should().Be(Generic);
    }

    [Fact]
    public void AValueOutsideWritableValues_KeepsTheGenericRefusal()
    {
        var model = Model(t => t.WithColumnMetadata("profile_id", MetadataKeys.Policy.WritableValues, "1"));

        Refusal(model, "people.admin", profile: 9).Should().Be(Generic);
    }

    [Fact]
    public void TwoColumnsWithTheSameSentence_AnswerIt()
    {
        var model = Model(t => t
            .WithColumnMetadata("cost_rate", MetadataKeys.Policy.WriteRequires, "people.permissions")
            .WithColumnMetadata("cost_rate", MetadataKeys.Policy.WriteRequiresMessage, Sentence));

        var data = new Dictionary<string, object?> { ["id"] = 1, ["profile_id"] = 9, ["cost_rate"] = 1.5 };
        PolicyMutationTransformer.Refuse(model.GetTableFromDbName("people"), model.TypeMapper, MutationType.Update, data,
            Caller("people.admin"), mutationState: null)!.Errors.Should().Equal(Sentence);
    }

    [Fact]
    public void AnOperationIdReplay_IsRefusedWithTheSentence()
    {
        var model = Model(_ => { });

        var replay = () => OperationIdExecution.AuthorizeReplay(model.GetTableFromDbName("people"), model.TypeMapper,
            MutationAction.Insert, new Dictionary<string, object?> { ["name"] = "bo", ["profile_id"] = 1 }, null,
            Caller("people.admin"));

        replay.Should().Throw<BifrostExecutionError>().Which.Message.Should().Be(Sentence);
    }

    [Theory]
    [InlineData("main.people.name { write-requires-message: Ask someone. }", "*no 'write-requires'*")]
    public async Task ModelLoad_RefusesASentenceWithNoGrantToAnswer(string rule, string message)
    {
        var load = () => new DbModelLoader(new SqliteDbConnFactory(_connString),
            new MetadataLoader(Rules.Append(rule).ToArray())).LoadAsync();

        await load.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
    }

    // ---- harness ----

    private static IDbModel Model(Action<DbModelTestFixture.TableBuilder> extra)
        => DbModelTestFixture.Create()
            .WithTable("people", t =>
            {
                t.WithPrimaryKey("id")
                    .WithColumn("name")
                    .WithColumn("profile_id", "int", isNullable: true)
                    .WithColumn("cost_rate", "decimal", isNullable: true)
                    .WithMetadata(MetadataKeys.Policy.Actions, "read,create,update")
                    .WithColumnMetadata("profile_id", MetadataKeys.Policy.WriteRequires, "people.permissions")
                    .WithColumnMetadata("profile_id", MetadataKeys.Policy.WriteRequiresMessage, Sentence)
                    .WithColumnMetadata("cost_rate", MetadataKeys.Policy.WriteRequires, "rates.manage");
                extra(t);
            })
            .Build();

    private static string Refusal(IDbModel model, string grant, int profile = 9)
    {
        var data = new Dictionary<string, object?> { ["id"] = 1, ["profile_id"] = profile };
        return PolicyMutationTransformer.Refuse(model.GetTableFromDbName("people"), model.TypeMapper, MutationType.Update, data,
            Caller(grant), mutationState: null)!.Errors.Should().ContainSingle().Subject;
    }

    private static Dictionary<string, object?> Caller(params string[] grants)
        => new() { ["user_id"] = "u-1", ["roles"] = grants };

    private static (string Message, string? Code) Single(ExecutionResult result)
    {
        result.Errors.Should().NotBeNull().And.ContainSingle();
        return (result.Errors![0].Message, result.Errors[0].Code);
    }

    private async Task<ExecutionResult> Mutate(string document, params string[] grants)
    {
        var model = await new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(Rules)).LoadAsync();
        var schema = DbSchema.FromModel(model);
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new PolicyMutationTransformer() },
        });
        await using var provider = services.BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = document;
            options.RequestServices = provider;
            options.UserContext = Caller(grants);
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(_connString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

    private async Task<long> Count(string where)
    {
        await using var cmd = new SqliteCommand($"SELECT COUNT(*) FROM people WHERE {where}", _keepAlive);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
