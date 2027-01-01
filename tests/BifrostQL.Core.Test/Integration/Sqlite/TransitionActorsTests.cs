using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.ComputedColumns;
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
/// <c>transition-actors</c>, <c>transition-not-by</c> over a record column, and
/// <c>transition-not-by-messages</c>, driven through GraphQL against SQLite: a week a person
/// submitted, or resubmitted, is not approvable by them, the offer (<c>_availableTransitions</c>)
/// says so without the caller selecting the author columns, and the refusal says what to do.
/// </summary>
public sealed class TransitionActorsTests : IAsyncLifetime
{
    private const string Sentence = "You are recorded as this week's submitter, so another approver has to approve it.";

    private readonly string _connString = $"Data Source=transition_actors_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    private const string StateMachine =
        "main.weeks { state-column: status; initial-state: submitted; states: open, submitted, approved; " +
        "transitions: submitted->open|open->submitted|submitted->approved|approved->open; " +
        "transition-not-by: submitted->approved:created_by, submitted->approved:submitted_by; " +
        "transition-actors: submitted:submitted_by; " +
        "transition-not-by-messages: submitted->approved = " + Sentence + " }";

    private static readonly string[] BaseRules =
    {
        ":root { user-audit-key: user_id }",
        "main.weeks.created_by { populate: created-by }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await Exec("""
            CREATE TABLE weeks (
                id INTEGER PRIMARY KEY,
                owner TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'submitted',
                created_by TEXT NULL,
                submitted_by TEXT NULL,
                note TEXT NULL
            );
            """);
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    // ---- X-20: who moved the row into the from state ----

    [Fact]
    public async Task Insert_RecordsTheSubmitter_AndAClientValueIsDropped()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\", submitted_by: \"[\\\"someone\\\"]\" }) }"));

        Actors(await Scalar("SELECT submitted_by FROM weeks WHERE id = 1")).Should().Equal("member");
    }

    [Fact]
    public async Task Insert_IntoAnotherState_RecordsAnEmptyList()
    {
        var model = await LoadAsync(StateMachine.Replace("initial-state: submitted", "initial-state: open"));

        await Ok(await Mutate(model, "member", "mutation { weeks(insert: { owner: \"member\", status: \"open\" }) }"));

        (await Scalar("SELECT submitted_by FROM weeks WHERE id = 1")).Should().Be("[]");
    }

    [Fact]
    public async Task ResubmittingAMembersWeek_BarsTheResubmitter_NotAnotherApprover()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        await Ok(await SetStatus("pm", 1, "open"));
        await Ok(await SetStatus("pm", 1, "submitted"));

        Actors(await Scalar("SELECT submitted_by FROM weeks WHERE id = 1")).Should().Equal("member", "pm");

        var byResubmitter = await SetStatus("pm", 1, "approved");
        Messages(byResubmitter).Should().Be(Sentence);
        (await Status(1)).Should().Be("submitted");

        await Ok(await SetStatus("people-admin", 1, "approved"));
        (await Status(1)).Should().Be("approved");
    }

    [Fact]
    public async Task EveryEarlierSubmitter_StaysBarred_HoweverManySubmissionsFollow()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        await Ok(await SetStatus("pm", 1, "open"));
        await Ok(await SetStatus("pm", 1, "submitted"));
        await Ok(await SetStatus("people-admin", 1, "open"));
        await Ok(await SetStatus("people-admin", 1, "submitted"));

        Messages(await SetStatus("pm", 1, "approved")).Should().Be(Sentence);
        Messages(await SetStatus("member", 1, "approved")).Should().Be(Sentence);
        (await Status(1)).Should().Be("submitted");

        await Ok(await SetStatus("exec", 1, "approved"));
    }

    [Fact]
    public async Task TheCreator_IsBarred_WhenSomeoneElseResubmittedTheirWeek()
    {
        await Ok(await Mutate("admin", "mutation { weeks(insert: { owner: \"admin\" }) }"));
        await Ok(await SetStatus("people-admin", 1, "open"));
        await Ok(await SetStatus("people-admin", 1, "submitted"));

        Messages(await SetStatus("admin", 1, "approved")).Should().Be(Sentence);
        await Ok(await SetStatus("exec", 1, "approved"));
    }

    [Fact]
    public async Task AnUnrecordedRow_IsApprovedByNobody_EvenAfterResubmission_UntilSubmittedAfresh()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        await Exec("UPDATE weeks SET submitted_by = NULL WHERE id = 1");

        Messages(await SetStatus("people-admin", 1, "approved")).Should().Be("State transition is not permitted.");
        await Ok(await SetStatus("pm", 1, "open"));
        await Ok(await SetStatus("pm", 1, "submitted"));
        Messages(await SetStatus("people-admin", 1, "approved")).Should().Be("State transition is not permitted.");
        (await Scalar("SELECT submitted_by FROM weeks WHERE id = 1")).Should().BeNull("a missing record stays missing");

        await Ok(await Mutate("people-admin", "mutation { weeks(delete: { id: 1 }) }"));
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        var fresh = Convert.ToInt32(await Scalar("SELECT id FROM weeks"));
        await Ok(await SetStatus("people-admin", fresh, "approved"));
    }

    [Fact]
    public async Task AnEmptyOrUnreadableRecord_RefusesEveryone()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        await Exec("UPDATE weeks SET submitted_by = '[]' WHERE id = 1");
        Messages(await SetStatus("people-admin", 1, "approved")).Should().Be("State transition is not permitted.");

        await Exec("UPDATE weeks SET submitted_by = 'not json' WHERE id = 1");
        Messages(await SetStatus("people-admin", 1, "approved")).Should().Be("State transition is not permitted.");
        (await Status(1)).Should().Be("submitted");
    }

    [Fact]
    public async Task AClient_CannotRewriteTheRecord_OnAnyWrite()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        await Ok(await SetStatus("pm", 1, "open"));
        await Ok(await SetStatus("pm", 1, "submitted"));

        var alongside = await Mutate("pm", "mutation { weeks(update: { id: 1, note: \"n\", submitted_by: \"[\\\"member\\\"]\" }) }");
        await Ok(alongside);
        var alone = await Mutate("pm", "mutation { weeks(update: { id: 1, submitted_by: \"[\\\"member\\\"]\" }) }");
        Messages(alone).Should().Be(StateMachineMutationTransformer.RecordOnlyWriteMessage);
        alone.Errors!.Single().Code.Should().Be(BifrostExecutionError.ColumnReadOnlyCode);
        var inBatch = await Mutate("pm",
            "mutation { weeks_batch(actions: [{ update: { id: 1, note: \"b\", submitted_by: \"[\\\"member\\\"]\" } }]) }");
        await Ok(inBatch);

        Actors(await Scalar("SELECT submitted_by FROM weeks WHERE id = 1")).Should().Equal("member", "pm");
        Messages(await SetStatus("pm", 1, "approved")).Should().Be(Sentence);
    }

    [Fact]
    public async Task AnAnonymousResubmission_LeavesTheRecordMissing()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        await Ok(await SetStatus("pm", 1, "open"));
        await Ok(await SetStatus(null, 1, "submitted"));

        (await Scalar("SELECT submitted_by FROM weeks WHERE id = 1")).Should().BeNull();
    }

    // ---- X-19: the offer follows the write, and the refusal says what to do ----

    [Fact]
    public async Task AvailableTransitions_LeavesOutWhatTheWriteRefuses_WithoutSelectingTheAuthorColumns()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));
        await Ok(await SetStatus("pm", 1, "open"));
        await Ok(await SetStatus("pm", 1, "submitted"));

        (await Offered("member", 1)).Should().BeEquivalentTo("open");
        (await Offered("pm", 1)).Should().BeEquivalentTo("open");
        (await Offered("people-admin", 1)).Should().BeEquivalentTo("open", "approved");
        (await Offered(null, 1)).Should().BeEquivalentTo("open");

        await Exec("UPDATE weeks SET submitted_by = NULL WHERE id = 1");
        (await Offered("people-admin", 1)).Should().BeEquivalentTo("open");
    }

    [Fact]
    public async Task WithoutAMessage_TheRefusalStaysGeneric()
    {
        var model = await LoadAsync(StateMachine[..StateMachine.IndexOf("; transition-not-by-messages", StringComparison.Ordinal)] + " }");
        await Ok(await Mutate(model, "member", "mutation { weeks(insert: { owner: \"member\" }) }"));

        Messages(await Mutate(model, "member", "mutation { weeks(update: { id: 1, status: \"approved\" }) }"))
            .Should().Be("State transition is not permitted.");
    }

    [Fact]
    public async Task TheMessage_AnswersOnlyTheRuleItNames()
    {
        await Ok(await Mutate("member", "mutation { weeks(insert: { owner: \"member\" }) }"));

        // approved is not reachable from open: an undeclared transition keeps the generic denial.
        await Ok(await SetStatus("pm", 1, "open"));
        Messages(await SetStatus("member", 1, "approved")).Should().Be("State transition is not permitted.");
    }

    // ---- model load ----

    [Theory]
    [InlineData("transition-actors: closed:submitted_by", "*closed*")]
    [InlineData("transition-actors: submitted:missing", "*missing*")]
    [InlineData("transition-actors: submitted:owner", "*nullable*")]
    [InlineData("transition-actors: submitted:created_by", "*its own*")]
    [InlineData("transition-actors: submitted:status_note", "*default*")]
    [InlineData("transition-actors: open:submitted_by", "*records state 'open'*")]
    [InlineData("transition-not-by-messages: submitted->open = Nope.", "*no 'transition-not-by' rule*")]
    [InlineData("transition-not-by-messages: submitted->approved", "*Sentence*")]
    public async Task ModelLoad_RefusesAMisdeclaredRecordOrMessage(string replacement, string message)
    {
        await Exec("ALTER TABLE weeks ADD COLUMN status_note TEXT NULL DEFAULT '[]'");
        var rule = replacement.StartsWith("transition-actors", StringComparison.Ordinal)
            ? StateMachine.Replace("transition-actors: submitted:submitted_by", replacement)
            : StateMachine.Replace("transition-not-by-messages: submitted->approved = " + Sentence, replacement);

        var load = () => LoadAsync(rule);

        await load.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public async Task ModelLoad_RefusesARecordWithoutAnActorClaim()
    {
        var load = () => new DbModelLoader(new SqliteDbConnFactory(_connString),
            new MetadataLoader(new[] { StateMachine.Replace("transition-not-by: submitted->approved:created_by, ", "transition-not-by: ") })).LoadAsync();

        await load.Should().ThrowAsync<InvalidOperationException>().WithMessage("*user-audit-key*");
    }

    // ---- harness ----

    private async Task<string[]?> Offered(string? user, int id)
    {
        var result = await Query(user, $"{{ weeks(filter: {{ id: {{ _eq: {id} }} }}) {{ data {{ id _availableTransitions }} }} }}");
        await Ok(result);
        var json = new GraphQLSerializer().Serialize(result);
        using var doc = JsonDocument.Parse(json);
        var row = doc.RootElement.GetProperty("data").GetProperty("weeks").GetProperty("data")[0];
        row.TryGetProperty("created_by", out _).Should().BeFalse("the query does not select the author columns");
        return row.GetProperty("_availableTransitions").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    private static Task Ok(ExecutionResult result)
    {
        result.Errors.Should().BeNullOrEmpty(Messages(result));
        return Task.CompletedTask;
    }

    private static string Messages(ExecutionResult result)
        => string.Join(" | ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>());

    private static string[] Actors(object? stored)
        => JsonSerializer.Deserialize<string[]>((string)stored!)!;

    private Task<ExecutionResult> SetStatus(string? user, int id, string status)
        => Mutate(user, $"mutation {{ weeks(update: {{ id: {id}, status: \"{status}\" }}) }}");

    private async Task<ExecutionResult> Mutate(string? user, string document)
        => await Mutate(await LoadAsync(StateMachine), user, document);

    private async Task<ExecutionResult> Mutate(IDbModel model, string? user, string document)
    {
        var schema = DbSchema.FromModel(model);
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new StateMachineMutationTransformer(), new AuditMutationTransformer() },
        });
        await using var provider = services.BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = document;
            options.RequestServices = provider;
            options.UserContext = UserContext(user);
            options.Extensions = Extensions(model, schema);
        });
    }

    private async Task<ExecutionResult> Query(string? user, string document)
    {
        var model = await LoadAsync(StateMachine);
        var schema = DbSchema.FromModel(model);
        var services = new ServiceCollection();
        services.AddSingleton<IComputedColumnProviders>(new ComputedColumnProviders(new IComputedColumnProvider[] { new StateMachineTransitionsProvider() }));
        await using var provider = services.BuildServiceProvider();
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = document;
            options.RequestServices = provider;
            options.UserContext = UserContext(user);
            options.Extensions = Extensions(model, schema);
        });
    }

    private static Dictionary<string, object?> UserContext(string? user)
    {
        var context = new Dictionary<string, object?>();
        if (user is not null)
            context["user_id"] = user;
        return context;
    }

    private Inputs Extensions(IDbModel model, ISchema schema) => new(new Dictionary<string, object?>
    {
        ["connFactory"] = new SqliteDbConnFactory(_connString),
        ["model"] = model,
        ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
    });

    private Task<IDbModel> LoadAsync(string stateMachine)
        => new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(BaseRules.Append(stateMachine).ToArray())).LoadAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    private async Task<string> Status(int id) => (string)(await Scalar($"SELECT status FROM weeks WHERE id = {id}"))!;
}
