using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Operations;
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
/// States are compared ignoring case, so a write may spell one as it likes; what is stored, and what
/// the transition observers are told, is the spelling <c>states</c> declares. The declared spellings
/// here are mixed case, so neither lower-casing nor upper-casing what was sent would pass.
/// </summary>
public sealed class StateSpellingTests : IAsyncLifetime
{
    private static readonly string[] Rules =
    {
        ":root { user-audit-key: user_id; operations: sendInvoice }",
        "main.invoices { state-column: status; initial-state: DRAFT; states: Draft,Sent,Paid; " +
        "transitions: Draft->Sent|Sent->Paid[cashier]; transition-actors: Paid:paid_by }",
    };

    private readonly string _connString = $"Data Source=state_spelling_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly Observer _observer = new();
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE folders (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("""
            CREATE TABLE invoices (
                id INTEGER PRIMARY KEY,
                folder_id INTEGER NULL REFERENCES folders(id),
                status TEXT NOT NULL DEFAULT 'Draft',
                paid_by TEXT NULL,
                note TEXT NULL
            )
            """);
        await Exec("INSERT INTO folders VALUES (1, 'a')");
        // Rows 2 and 3 were stored in another casing, as a write before this rule left them. The next
        // row SQLite inserts gets id 5.
        await Exec("""
            INSERT INTO invoices(id, folder_id, status, paid_by) VALUES
                (1, 1, 'Paid', '[]'), (2, 1, 'PAID', '[]'), (3, 1, 'SENT', '[]'), (4, 1, 'Draft', '[]')
            """);
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Theory]
    [InlineData("draft")]
    [InlineData("DRAFT")]
    public async Task Insert_StoresTheDeclaredSpelling(string sent)
    {
        await Mutate($"mutation {{ invoices(insert: {{ status: \"{sent}\" }}) }}");

        (await Status(5)).Should().Be("Draft");
    }

    [Fact]
    public async Task SameStateUpdate_WithoutAGrant_StoresTheDeclaredSpelling()
    {
        await Mutate("mutation { invoices(update: { id: 1, status: \"PAID\" }) }");

        (await Status(1)).Should().Be("Paid");
        _observer.Transitions.Should().BeEmpty("the row did not change state");
    }

    [Fact]
    public async Task SameStateUpdate_OverARowStoredInAnotherCasing_StoresTheDeclaredSpelling()
    {
        await Mutate("mutation { invoices(update: { id: 2, status: \"paid\" }) }");

        (await Status(2)).Should().Be("Paid");
        _observer.Transitions.Should().BeEmpty();
    }

    [Fact]
    public async Task Transition_FromARowStoredInAnotherCasing_IsMade_AndReportedInTheDeclaredSpelling()
    {
        await Mutate("mutation { invoices(update: { id: 3, status: \"paid\" }) }", role: "cashier");

        (await Status(3)).Should().Be("Paid");
        (await Scalar("SELECT paid_by FROM invoices WHERE id = 3")).Should().Be("[\"ann\"]");
        _observer.Transitions.Should().Equal("Sent->Paid");
    }

    [Theory]
    [InlineData("update: { id: 3, status: \"PAID\" }")]
    [InlineData("update: { id: 4, status: \"PAID\" }")]
    public async Task ARefusedWrite_StaysRefused(string action)
    {
        var result = await Execute($"mutation {{ invoices({action}) }}", role: null);

        result.Errors.Should().ContainSingle()
            .Which.Message.Should().Contain(StateMachineMutationTransformer.InvalidTransitionMessage);
        (await Status(3)).Should().Be("SENT");
        (await Status(4)).Should().Be("Draft");
    }

    [Fact]
    public async Task Batch_StoresTheDeclaredSpelling_ForEveryVerb()
    {
        await Mutate("""
            mutation { invoices_batch(actions: [
                { insert: { status: "draft" } },
                { update: { id: 4, status: "sent" } },
                { upsert: { id: 11, status: "dRaFt" } },
                { upsert: { id: 2, status: "paid" } }
            ]) }
            """);

        (await Status(5)).Should().Be("Draft");
        (await Status(4)).Should().Be("Sent");
        (await Status(11)).Should().Be("Draft");
        (await Status(2)).Should().Be("Paid");
        _observer.Transitions.Should().Equal("Draft->Sent");
    }

    [Fact]
    public async Task Upsert_StoresTheDeclaredSpelling_WhetherItInsertsOrUpdates()
    {
        await Mutate("mutation { invoices(upsert: { id: 10, status: \"draft\" }) }");
        await Mutate("mutation { invoices(upsert: { id: 4, status: \"SENT\" }) }");

        (await Status(10)).Should().Be("Draft");
        (await Status(4)).Should().Be("Sent");
    }

    [Fact]
    public async Task Delta_StoresTheDeclaredSpelling()
    {
        await Mutate("""
            mutation { invoices(delta: {
                inserted: [{ status: "draft" }],
                updated: [{ id: 4, status: "sent" }]
            }) }
            """);

        (await Status(5)).Should().Be("Draft");
        (await Status(4)).Should().Be("Sent");
    }

    [Theory]
    [InlineData("save")]
    [InlineData("sync")]
    public async Task NestedWrite_StoresTheDeclaredSpelling(string verb)
    {
        // sync deletes the children it does not list, so each is listed with what it holds.
        var kept = verb == "sync"
            ? ", { id: 1, status: \"Paid\" }, { id: 2, status: \"PAID\" }, { id: 3, status: \"SENT\" }"
            : "";

        await Mutate($"mutation {{ folders({verb}: {{ id: 1, name: \"b\", " +
                     $"invoices: [{{ id: 4, status: \"sent\" }}, {{ status: \"draft\" }}{kept}] }}) }}");

        (await Status(4)).Should().Be("Sent");
        (await Status(5)).Should().Be("Draft");
        _observer.Transitions.Should().Equal("Draft->Sent");
    }

    [Fact]
    public async Task AServerOperation_StoresTheDeclaredSpelling()
    {
        await Mutate("mutation { sendInvoice }");

        (await Status(10)).Should().Be("Draft");
        (await Status(4)).Should().Be("Sent");
        _observer.Transitions.Should().Equal("Draft->Sent");
    }

    /// <summary>
    /// A state column that is also a lookup enum is written by enum name, and stores the lookup
    /// row's value, which the foreign key names: the declared spelling does not replace either.
    /// </summary>
    [Fact]
    public async Task AnEnumStateColumn_StoresTheLookupValue()
    {
        await Exec("CREATE TABLE codes (code TEXT PRIMARY KEY)");
        await Exec("INSERT INTO codes VALUES ('draft')");
        await Exec("CREATE TABLE tickets (id INTEGER PRIMARY KEY, status TEXT NOT NULL REFERENCES codes(code))");
        var model = (DbModel)await new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(new[]
        {
            "main.codes { enum: code }",
            "main.tickets { state-column: status; initial-state: Draft; states: Draft,Sent; transitions: Draft->Sent }",
        })).LoadAsync();
        var codes = EnumTableKey.Of(model.GetTableFromDbName("codes"));
        model.EnumColumns = EnumColumnMap.Build(model,
            new Dictionary<EnumTableKey, IReadOnlyList<EnumValueEntry>> { [codes] = new[] { new EnumValueEntry("DRAFT", "draft") } },
            new Dictionary<EnumTableKey, string> { [codes] = "code" });

        await Mutate("mutation { tickets(insert: { status: DRAFT }) }", model: model);

        (await Scalar("SELECT status FROM tickets WHERE id = 1")).Should().Be("draft");
    }

    // ---- harness ----

    private sealed class Observer : IStateTransitionObserver
    {
        public List<string> Transitions { get; } = new();

        public ValueTask OnTransitionAsync(StateTransitionInfo transition, IDictionary<string, object?> userContext)
        {
            Transitions.Add($"{transition.From}->{transition.To}");
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Inserts invoice 10 and sends invoice 4, spelling both states its own way.</summary>
    private sealed class SendInvoice : IBifrostOperation
    {
        public string Name => "sendInvoice";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => ": Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            await context.InsertAsync("invoices", new Dictionary<string, object?> { ["id"] = 10, ["status"] = "DRAFT" });
            return await context.UpdateAsync("invoices", new Dictionary<string, object?> { ["id"] = 4, ["status"] = "sENT" });
        }
    }

    private async Task Mutate(string document, string? role = null, IDbModel? model = null)
    {
        var result = await Execute(document, role, model);
        result.Errors.Should().BeNullOrEmpty(string.Join(" | ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>()));
    }

    private async Task<ExecutionResult> Execute(string document, string? role, IDbModel? model = null)
    {
        model ??= await new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(Rules)).LoadAsync();
        var schema = DbSchema.FromModel(model, null, new IBifrostOperation[] { new SendInvoice() });
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new StateMachineMutationTransformer(), new EnumValueMutationTransformer() },
        });
        services.AddSingleton(new StateTransitionObservers(new IStateTransitionObserver[] { _observer }));
        await using var provider = services.BuildServiceProvider();
        var userContext = new Dictionary<string, object?> { ["user_id"] = "ann" };
        if (role is not null)
            userContext[MetadataKeys.Auth.DefaultRolesContextKey] = new[] { role };
        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = document;
            options.RequestServices = provider;
            options.UserContext = userContext;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(_connString),
                ["model"] = model,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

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

    private async Task<string?> Status(int id) => (string?)await Scalar($"SELECT status FROM invoices WHERE id = {id}");
}
