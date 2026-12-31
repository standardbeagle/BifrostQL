using System.Security.Claims;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Workflows;
using BifrostQL.Model;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.Types;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The multi-step renewal of the workflow-mutations guide, run through the real executor: every
/// write of one <c>RunInTransactionAsync</c> call and
/// every step of one workflow run commits or rolls back together.
/// </summary>
[Collection("PolicyBypassPrevention")]
public sealed class WorkflowExecutorTransactionTests : IAsyncLifetime
{
    private const string GraphQlPath = "/graphql";

    private string _connectionString = null!;
    private SqliteConnection _keepAlive = null!;
    private SqliteDbConnFactory _connFactory = null!;
    private IDbModel _model = null!;
    private ISchema _schema = null!;
    private ProfileModelCache _profileCache = null!;
    private BifrostProfileRegistry _profileRegistry = null!;

    // The "policy" profile activates the built-in policy + tenant transformers.
    // The empty default profile runs raw (no opt-in modules), so these executor
    // proofs select a profile that lists those modules.
    private const string ProfileName = "policy";

    private readonly RecordingObserver _observer = new();

    private static readonly string[] PolicyMetadata =
    {
        ":root { policy-admin-role: admin; operation-id-store: main.operation_ids }",
        "main.operation_ids { visibility: hidden }",
        "main.receipts { operation-id: optional }",
        "main.strict { operation-id: required }",
        "main.memberships { tenant-filter: tenant_id }",
        "main.payments { tenant-filter: tenant_id }",
        "main.audit_log { tenant-filter: tenant_id; policy-actions: read,create }",
        "main.gated { approval: enabled; approver-role: approver }",
    };

    public async ValueTask InitializeAsync()
    {
        _connectionString = $"Data Source=bifrost_workflow_tx_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();

        _connFactory = new SqliteDbConnFactory(_connectionString);

        await using (var conn = new SqliteConnection(_connectionString))
        {
            await conn.OpenAsync();
            var ddl = new SqliteCommand(
                @"CREATE TABLE memberships (
                    membership_id INTEGER PRIMARY KEY,
                    tenant_id INTEGER NOT NULL,
                    status TEXT NOT NULL
                );
                CREATE TABLE payments (
                    payment_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    tenant_id INTEGER NOT NULL,
                    membership_id INTEGER NOT NULL,
                    amount INTEGER NOT NULL
                );
                CREATE TABLE audit_log (
                    audit_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    tenant_id INTEGER NOT NULL,
                    actor_user_id TEXT,
                    action TEXT NOT NULL CHECK (action <> 'refused'),
                    entity_type TEXT NOT NULL,
                    entity_id TEXT NOT NULL,
                    summary TEXT
                );
                CREATE TABLE invoices ([invoice-no] INTEGER PRIMARY KEY AUTOINCREMENT, title TEXT NOT NULL);
                CREATE TABLE lines (invoice INTEGER NOT NULL, position INTEGER NOT NULL, text TEXT NOT NULL, PRIMARY KEY (invoice, position));
                CREATE TABLE gated (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE receipts (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE strict (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE operation_ids (
                    tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL,
                    table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL,
                    input_hash TEXT NOT NULL, result TEXT NULL, created_at TEXT NOT NULL,
                    PRIMARY KEY (tenant, caller, operation_id, field_name)
                );", conn);
            await ddl.ExecuteNonQueryAsync();

            var seed = new SqliteCommand(
                @"INSERT INTO memberships VALUES (1, 1, 'expired'), (2, 2, 'expired');
                  INSERT INTO invoices VALUES (6, 'December'); DELETE FROM invoices;", conn);
            await seed.ExecuteNonQueryAsync();
        }

        var metadataLoader = new MetadataLoader(PolicyMetadata);
        var loader = new DbModelLoader(_connFactory, metadataLoader);

        _profileRegistry = new BifrostProfileRegistry();
        _profileRegistry.Add(new BifrostProfile
        {
            Name = ProfileName,
            Modules = new[] { "policy", "tenant-filter" },
        });

        var read = await loader.ReadAsync();
        _profileCache = new ProfileModelCache(loader, read, PolicyMetadata, null, _profileRegistry);
        (_model, _schema) = _profileCache.GetFor(ProfileName);
    }

    public async ValueTask DisposeAsync()
    {
        await _keepAlive.DisposeAsync();
    }

    /// <summary>
    /// Builds the request services the executor depends on, wiring the policy
    /// and tenant transformers exactly as the production host configures them.
    /// </summary>
    private ServiceProvider BuildRequestServices()
    {
        var filterTransformers = new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[]
            {
                new PolicyFilterTransformer(),
                new TenantFilterTransformer(),
            },
        };

        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(GraphQlPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            { "connFactory", _connFactory },
            { "model", _model },
            { "dbSchema", _schema },
            { "profileModelCache", _profileCache },
        })));

        var services = new ServiceCollection();
        services.AddSingleton(_profileRegistry);
        services.AddSingleton<IFilterTransformers>(filterTransformers);
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[]
            {
                new PolicyMutationTransformer(),
                new TenantMutationTransformer(),
            },
        });
        services.AddSingleton<IQueryTransformerService>(new QueryTransformerService(filterTransformers));
        services.AddSingleton(pathCache);
        services.AddSingleton(new MutationObservers(new IMutationObserver[] { _observer }));
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Constructs the executor against a real <see cref="DocumentExecuter"/>,
    /// and a user context for the given role/tenant — the same context shape
    /// <see cref="HttpContextWorkflowExtensions.GetBifrostUserContextAsync"/> yields (no grant
    /// resolver is registered, so the synchronous projection is the same one).
    /// </summary>
    private (BifrostWorkflowExecutor Executor, IDictionary<string, object?> UserContext, ServiceProvider Provider)
        BuildExecutor(string role, int tenantId)
    {
        var provider = BuildRequestServices();
        var httpContext = new DefaultHttpContext { RequestServices = provider };
        // The middleware resolves the active profile from the request; the workflow
        // executor reuses this HttpContext, so select the policy profile here.
        httpContext.Request.QueryString = new QueryString($"?profile={ProfileName}");
        provider.GetRequiredService<IHttpContextAccessor>().HttpContext = httpContext;

        var executor = new BifrostWorkflowExecutor(
            new DocumentExecuter(),
            provider.GetRequiredService<PathCache<Inputs>>(),
            provider);

        var userContext = BuildUserContext(role, tenantId);
        return (executor, userContext, provider);
    }

    private static IDictionary<string, object?> BuildUserContext(string role, int tenantId)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "user-1"),
            new(LocalAuthClaims.Provider, "local"),
            new(LocalAuthClaims.Tenant, tenantId.ToString()),
            new(ClaimTypes.Role, role),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Test"));
        var context = new DefaultHttpContext { User = principal };
        return BifrostQL.Core.Auth.UserContexts.Copy(BifrostAuthContextFactory.Instance.CreateUserContext(context));
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync();
        return (long)(await new SqliteCommand(sql, conn).ExecuteScalarAsync())!;
    }

    private Task<long> RenewedAsync() => CountAsync("SELECT count(*) FROM memberships WHERE status = 'active'");
    private Task<long> PaymentsAsync() => CountAsync("SELECT count(*) FROM payments");
    private Task<long> AuditRowsAsync() => CountAsync("SELECT count(*) FROM audit_log");

    // The guide's renewal: a guarded transition, a payment, and the audit row naming that payment.
    private static async Task<object?> RenewAsync(
        IWorkflowTransaction tx, IDictionary<string, object?> user, string auditAction, int membershipId = 1)
    {
        await tx.TransitionAsync(new WorkflowTransition("memberships", membershipId, "status", "expired", "active"), user);
        var paymentId = await tx.InsertAsync("payments", new { tenant_id = 1, membership_id = membershipId, amount = 99 }, user);
        await tx.InsertAsync("audit_log", new
        {
            tenant_id = 1,
            action = auditAction,
            entity_type = "payments",
            entity_id = Convert.ToString(paymentId),
        }, user);
        return paymentId;
    }

    [Fact]
    public async Task RunInTransaction_AllStepsSucceed_CommitsAllThreeRows_AndInsertReturnsTheKey()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        var paymentId = await executor.RunInTransactionAsync(async tx =>
        {
            var id = await RenewAsync(tx, user, "membership.renewed");
            (await tx.QuerySingleAsync("memberships", 1, user))!["status"].Should().Be("active", "a read sees the transaction's own write");
            _observer.Seen.Should().BeEmpty("nothing has committed yet");
            return id;
        });

        Convert.ToInt64(paymentId).Should().Be(await CountAsync("SELECT payment_id FROM payments"));
        (await CountAsync("SELECT count(*) FROM audit_log a JOIN payments p ON a.entity_id = p.payment_id")).Should().Be(1);
        (await RenewedAsync()).Should().Be(1);
        _observer.Seen.Should().Equal("memberships", "payments", "audit_log");
    }

    [Fact]
    public async Task RunInTransaction_TheLastStepFails_CommitsNothing()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        var act = () => executor.RunInTransactionAsync(tx => RenewAsync(tx, user, "refused"));

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await RenewedAsync()).Should().Be(0);
        (await PaymentsAsync()).Should().Be(0);
        (await AuditRowsAsync()).Should().Be(0);
        _observer.Seen.Should().BeEmpty("no observer hears of a write that was rolled back");
    }

    [Fact]
    public async Task RunInTransaction_TheCallersOwnExceptionRollsBack_AndIsRethrownUnchanged()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        var own = new FormatException("the caller's own");

        var act = () => executor.RunInTransactionAsync<object?>(async tx =>
        {
            await RenewAsync(tx, user, "membership.renewed");
            throw own;
        });

        (await act.Should().ThrowAsync<FormatException>()).Which.Should().BeSameAs(own);
        (await PaymentsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RunInTransaction_ASwallowedFailure_StillRollsBack_AndIsReported()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        var act = () => executor.RunInTransactionAsync(async tx =>
        {
            try { await RenewAsync(tx, user, "refused"); }
            catch (InvalidOperationException) { }
            return true;
        });

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.InnerException.Should().BeOfType<BifrostExecutionError>();
        (await PaymentsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RunInTransaction_AnotherTenantsRow_IsStillOutOfReach()
    {
        // Membership 2 belongs to tenant 2: the scope changes the transaction, not the chain.
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        var row = await executor.RunInTransactionAsync(tx => tx.QuerySingleAsync("memberships", 2, user));
        var act = () => executor.RunInTransactionAsync(tx => RenewAsync(tx, user, "membership.renewed", membershipId: 2));

        row.Should().BeNull();
        await act.Should().ThrowAsync<InvalidOperationException>();
        (await RenewedAsync()).Should().Be(0);
        (await PaymentsAsync()).Should().Be(0);
    }

    /// <summary>
    /// An update that finds no row (no such membership, or another tenant's) passes, as it always did,
    /// unless the step says the row is required; then the run fails and takes back its other writes.
    /// </summary>
    [Theory]
    [InlineData(99, "", true)]
    [InlineData(99, ", \"required\": false", true)]
    [InlineData(99, ", \"required\": true", false)]
    [InlineData(2, ", \"required\": true", false)]
    [InlineData(1, ", \"required\": true", true)]
    public async Task Runner_AnUpdateStepThatRequiresItsRow(int membershipId, string required, bool succeeds)
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        var workflow = new WorkflowDefinition
        {
            Name = "renew",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep { Name = "pay", Type = "mutation", Payload = Json("""{ "table": "payments", "action": "insert", "values": { "tenant_id": 1, "membership_id": 1, "amount": 99 } }""") },
                new WorkflowStep { Name = "renew", Type = "mutation", Payload = Json($$"""{ "table": "memberships", "values": { "membership_id": {{membershipId}}, "status": "active" }{{required}} }""") },
            },
        };

        var result = await new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor)
            .RunAsync(workflow, new Dictionary<string, object?>(), user);

        result.Succeeded.Should().Be(succeeds);
        (await PaymentsAsync()).Should().Be(succeeds ? 1 : 0);
        (await RenewedAsync()).Should().Be(membershipId == 1 ? 1 : 0);
        if (!succeeds)
            result.Error.Should().Be(new WorkflowRunError("not_found", "Workflow row was not found.", "renew"));
    }

    [Fact]
    public async Task RunInTransaction_DeleteReturnsTheCount_AndRollsBackWithTheRest()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        var deleted = 0;
        var act = () => executor.RunInTransactionAsync(async tx =>
        {
            deleted = await tx.DeleteAsync("memberships", new { membership_id = 1 }, user);
            return await tx.InsertAsync("audit_log",
                new { tenant_id = 1, action = "refused", entity_type = "memberships", entity_id = "1" }, user);
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        deleted.Should().Be(1);
        (await CountAsync("SELECT count(*) FROM memberships")).Should().Be(2);
    }

    [Fact]
    public async Task RunInTransaction_AnApprovalGatedTable_IsRefused()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        var act = () => executor.RunInTransactionAsync(tx => tx.InsertAsync("gated", new { name = "x" }, user));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*approval-gated*");
    }

    /// <summary>
    /// A write that never reached a statement (an unknown column, a value the schema refuses, a
    /// gated table) failed its step as much as one the database refused.
    /// </summary>
    [Theory]
    [InlineData("unknown column")]
    [InlineData("invalid document")]
    [InlineData("gated table")]
    public async Task RunInTransaction_ASwallowedRefusalBeforeAnyStatement_StillRollsBack(string refusal)
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        var act = () => executor.RunInTransactionAsync(async tx =>
        {
            await RenewAsync(tx, user, "membership.renewed");
            var step = () => refusal switch
            {
                "unknown column" => tx.InsertAsync("payments", new { nope = 1 }, user),
                "invalid document" => tx.InsertAsync("payments", new { tenant_id = 1, membership_id = 1, amount = "many" }, user),
                _ => tx.InsertAsync("gated", new { name = "x" }, user),
            };
            await step.Should().ThrowAsync<Exception>();
            return true;
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await RenewedAsync()).Should().Be(0);
        (await PaymentsAsync()).Should().Be(0);
    }

    /// <summary>
    /// The request's operation id would run the write in a transaction of its own, which commits
    /// whatever the workflow does. Inside a workflow transaction the id is not used.
    /// </summary>
    [Fact]
    public async Task RunInTransaction_AWriteUnderARequestWithAnOperationId_RollsBackWithTheRest()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        BifrostQL.Core.Modules.OperationId.OperationIdConfig.Carry(user, "op-1");

        var act = () => executor.RunInTransactionAsync(async tx =>
        {
            await tx.InsertAsync("receipts", new { name = "first" }, user);
            await tx.InsertAsync("receipts", new { name = "second" }, user);
            return await RenewAsync(tx, user, "refused");
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await CountAsync("SELECT count(*) FROM receipts")).Should().Be(0);
        (await CountAsync("SELECT count(*) FROM operation_ids")).Should().Be(0);

        // The same call outside a transaction still records its id.
        await executor.InsertAsync("receipts", new { name = "alone" }, user);
        (await CountAsync("SELECT count(*) FROM operation_ids")).Should().Be(1);
    }

    [Fact]
    public async Task RunInTransaction_ATableThatRequiresAnOperationId_IsRefused()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        BifrostQL.Core.Modules.OperationId.OperationIdConfig.Carry(user, "op-1");

        var act = () => executor.RunInTransactionAsync(tx => tx.InsertAsync("strict", new { name = "x" }, user));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*requires an operation id*");
        (await CountAsync("SELECT count(*) FROM strict")).Should().Be(0);
    }

    [Fact]
    public async Task ATransactionThatHasEnded_AcceptsNoMoreCalls()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        IWorkflowTransaction kept = null!;
        await executor.RunInTransactionAsync(tx => Task.FromResult(kept = tx));

        var act = () => kept.InsertAsync("payments", new { tenant_id = 1, membership_id = 1, amount = 1 }, user);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*has ended*");
        (await PaymentsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ACallOutsideATransaction_StillCommitsOnItsOwn()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;

        await executor.InsertAsync("payments", new { tenant_id = 1, membership_id = 1, amount = 1 }, user);

        (await PaymentsAsync()).Should().Be(1);
    }

    // ---- A workflow run is one transaction ----

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static WorkflowDefinition Renewal(string auditAction) => new()
    {
        Name = "renew",
        Trigger = new WorkflowTrigger { Type = "manual" },
        Inputs = Json("""{ "type": "object" }"""),
        Steps = new[]
        {
            new WorkflowStep { Name = "activate", Type = "transition", Payload = Json("""{ "table": "memberships", "id": 1, "stateColumn": "status", "from": "expired", "to": "active" }""") },
            new WorkflowStep
            {
                Name = "pay",
                Type = "parallel",
                Payload = Json("""
                    { "steps": [
                      { "name": "fee", "type": "mutation", "payload": { "table": "payments", "action": "insert", "values": { "tenant_id": 1, "membership_id": 1, "amount": 99 } } },
                      { "name": "tax", "type": "mutation", "payload": { "table": "payments", "action": "insert", "values": { "tenant_id": 1, "membership_id": 1, "amount": 9 } } }
                    ] }
                    """),
            },
            new WorkflowStep { Name = "audit", Type = "mutation", Payload = Json($$"""{ "table": "audit_log", "action": "insert", "values": { "tenant_id": 1, "action": "{{auditAction}}", "entity_type": "memberships", "entity_id": "1" } }""") },
        },
    };

    [Theory]
    [InlineData("membership.renewed", true)]
    [InlineData("refused", false)]
    public async Task AWorkflowRun_CommitsEveryStepOrNone(string auditAction, bool succeeds)
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        var runner = new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor);

        var result = await runner.RunAsync(Renewal(auditAction), new Dictionary<string, object?>(), user);

        result.Succeeded.Should().Be(succeeds, result.Error?.Message);
        result.Trace.Should().Contain(t => t.StepName == "activate" && t.Succeeded).And
            .Contain(t => t.StepName == "audit" && t.Succeeded == succeeds);
        (await RenewedAsync()).Should().Be(succeeds ? 1 : 0);
        (await PaymentsAsync()).Should().Be(succeeds ? 2 : 0);
        (await AuditRowsAsync()).Should().Be(succeeds ? 1 : 0);
    }

    /// <summary>
    /// The branches of a <c>parallel</c> step share the run's transaction, so once one fails the others are
    /// turned away. The trace tells the one that failed from the ones that never ran.
    /// </summary>
    [Fact]
    public async Task AWorkflowRun_WhoseParallelBranchFails_TracesWhichBranchItWas()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        var workflow = new WorkflowDefinition
        {
            Name = "charge",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep
                {
                    Name = "charge",
                    Type = "parallel",
                    Payload = Json("""
                        { "steps": [
                          { "name": "fee", "type": "mutation", "payload": { "table": "payments", "action": "insert", "values": { "tenant_id": 1, "membership_id": 1, "amount": 99 } } },
                          { "name": "audit", "type": "mutation", "payload": { "table": "audit_log", "action": "insert", "values": { "tenant_id": 1, "action": "refused", "entity_type": "payments", "entity_id": "1" } } },
                          { "name": "tax", "type": "mutation", "payload": { "table": "payments", "action": "insert", "values": { "tenant_id": 1, "membership_id": 1, "amount": 9 } } }
                        ] }
                        """),
                },
            },
        };

        var result = await new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor)
            .RunAsync(workflow, new Dictionary<string, object?>(), user);

        result.Trace.Select(t => (t.StepName, t.Error)).Should().Equal(
            ("fee", null),
            ("audit", "Workflow step failed."),
            ("tax", "Workflow step did not run, because another step failed."),
            ("charge", "Workflow step failed."));
        (await PaymentsAsync()).Should().Be(0);
    }

    /// <summary>
    /// The output of an insert held only the values sent, so a workflow could not write a parent and then
    /// its children. It names the key as a query step does, by its GraphQL field.
    /// </summary>
    [Fact]
    public async Task AWorkflowRun_AnInsertStepsOutput_CarriesTheNewRowsKey()
    {
        var (executor, user, provider) = BuildExecutor("member", 1);
        await using var _ = provider;
        var workflow = new WorkflowDefinition
        {
            Name = "invoice",
            Trigger = new WorkflowTrigger { Type = "manual" },
            Steps = new[]
            {
                new WorkflowStep { Name = "invoice", Type = "mutation", Output = "invoice", Payload = Json("""{ "table": "invoices", "action": "insert", "values": { "title": "January" } }""") },
                new WorkflowStep { Name = "line", Type = "mutation", Output = "line", Payload = Json("""{ "table": "lines", "action": "insert", "values": { "invoice": "{{ steps.invoice.invoice_no }}", "position": 0, "text": "dues" } }""") },
                new WorkflowStep { Name = "read", Type = "query", Output = "read", Payload = Json("""{ "table": "invoices", "id": "{{ steps.invoice.invoice_no }}", "required": true }""") },
            },
        };

        var result = await new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), executor)
            .RunAsync(workflow, new Dictionary<string, object?>(), user);

        result.Error.Should().BeNull();
        (await CountAsync("SELECT invoice FROM lines")).Should().Be(7, "the line names the invoice the step before it wrote");
        result.Outputs["invoice"].Should().BeEquivalentTo(new Dictionary<string, object?> { ["title"] = "January", ["invoice_no"] = 7L });
        result.Outputs["line"].Should().BeEquivalentTo(new Dictionary<string, object?> { ["invoice"] = 7L, ["position"] = 0L, ["text"] = "dues" },
            "a key the caller chose stays as sent, 0 included");
        result.Outputs["read"].Should().BeAssignableTo<IDictionary<string, object?>>().Which["title"].Should().Be("January");
    }

    [Fact]
    public async Task AWorkflowRun_WhoseTransactionCannotOpen_Fails_AndACancelledOneThrows()
    {
        var runner = new WorkflowRunner(new Dictionary<string, WorkflowDefinition>(), new UnopenableExecutor());

        var result = await runner.RunAsync(Renewal("membership.renewed"), new Dictionary<string, object?>(), new Dictionary<string, object?>());
        var cancelled = () => runner.RunAsync(
            Renewal("membership.renewed"), new Dictionary<string, object?>(), new Dictionary<string, object?>(), new CancellationToken(true));

        result.Succeeded.Should().BeFalse();
        result.Error!.Code.Should().Be("step_failed");
        result.Error.Message.Should().NotContain("secret-host");
        result.Trace.Should().BeEmpty();
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class UnopenableExecutor : ITransactionalWorkflowExecutor
    {
        public Task<T> RunInTransactionAsync<T>(Func<IWorkflowTransaction, Task<T>> work, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("cannot connect to secret-host");
        }

        public Task<IDictionary<string, object?>?> QuerySingleAsync(string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task InsertAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> UpdateAsync(string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TransitionAsync(WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingObserver : IMutationObserver
    {
        public List<string> Seen { get; } = new();

        public ValueTask OnMutationAsync(MutationObserverContext context)
        {
            Seen.Add(context.Table.DbName);
            return ValueTask.CompletedTask;
        }
    }
}
