using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// End-to-end proof of the approval write-gate (Approval slice 2). A table opted into
/// <c>approval</c> must have its writes INTERCEPTED before commit: the intended change is
/// serialized into a <c>pending_changes</c> row (state <c>pending</c>) and the target write
/// is aborted, so ZERO rows change in the target table and EXACTLY ONE pending row lands.
///
/// The gate is an <see cref="IBeforeCommitMutationHook"/>, so it runs AFTER the security
/// mutation transformers (tenant pin, policy scope) have shaped the intent — the payload it
/// enqueues is the SCOPED intent, never the raw client input. The requester and tenant are
/// captured from the caller's user context, so a slice-3 replay runs under the requester's
/// scope, not the approver's. Every write path (single-row, batch, TreeSync) enqueues rather
/// than applies; there is no path that reaches SQL on a gated table.
/// </summary>
public sealed class ApprovalInterceptHookTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_approval_intercept_test;Mode=Memory;Cache=Shared";
    private const string EndpointPath = "/graphql";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;
    private static readonly EnvelopeKeyManager KeyManager = NewKeyManager();

    // orders: approval-gated AND tenant-filtered, so the same fixture proves both the
    // enqueue-not-apply invariant and that the serialized payload is the scoped intent.
    // blogs/posts: an approval-gated parent/child pair, both gated so the nested TreeSync
    // path diverts every node (no gated/ungated mixing). The root user-audit-key resolves
    // the requester from the caller's context.
    private static readonly string[] Rules =
    {
        ":root { user-audit-key: user_id }",
        "main.orders { approval: enabled; approver-role: manager; self-approve: false; tenant-filter: tenant_id; soft-delete: deleted_at }",
        "main.scoped_orders { approval: enabled; approver-role: manager; policy-actions: read,create,update,delete; policy-row-scope: tenant_id = {tenant_id}; policy-row-scope-roles: member }",
        "main.orders.secret { encrypt: aes-256-gcm; key-ref: config:approval; blind-index: secret_bidx }",
        "main.orders.created_by { populate: created-by }",
        "main.orders.updated_by { populate: updated-by }",
        "main.blogs { approval: enabled; approver-role: manager }",
        "main.posts { approval: enabled; approver-role: manager }",
        "main.gated_posts { approval: enabled; approver-role: manager }",
        // The store is read-only to every caller by policy, as a deployment that exposes the queue
        // for listing would declare it. Decisions must still work: they never write the store
        // through the mutation pipeline.
        "main.pending_changes { policy-actions: read; state-column: state; initial-state: pending; states: pending, approved, rejected, expired; transitions: pending->approved|pending->rejected|pending->expired }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        foreach (var drop in new[] { "gated_posts", "ungated_posts", "ungated_blogs", "scoped_orders", "orders", "pending_changes", "posts", "blogs" })
            await Exec($"DROP TABLE IF EXISTS {drop}");

        await Exec(
            """
            CREATE TABLE orders (
                id         INTEGER PRIMARY KEY,
                tenant_id  INTEGER NOT NULL,
                name       TEXT NOT NULL UNIQUE,
                secret     TEXT NULL,
                secret_bidx TEXT NULL,
                deleted_at TEXT NULL,
                created_by TEXT NULL,
                updated_by TEXT NULL
            )
            """);
        await Exec("INSERT INTO orders(id, tenant_id, name) VALUES (10, 1, 'seed-order')");
        await Exec("CREATE TABLE scoped_orders (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, name TEXT NOT NULL UNIQUE)");

        await Exec("CREATE TABLE blogs (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("CREATE TABLE ungated_blogs (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec(
            """
            CREATE TABLE gated_posts (
                id      INTEGER PRIMARY KEY,
                blog_id INTEGER NOT NULL REFERENCES ungated_blogs(id),
                title   TEXT NOT NULL
            )
            """);
        await Exec(
            """
            CREATE TABLE posts (
                id      INTEGER PRIMARY KEY,
                blog_id INTEGER NOT NULL REFERENCES blogs(id),
                title   TEXT NOT NULL
            )
            """);

        await Exec(
            """
            CREATE TABLE ungated_posts (
                id      INTEGER PRIMARY KEY,
                blog_id INTEGER NULL REFERENCES blogs(id),
                title   TEXT NOT NULL
            )
            """);

        // The pending_changes store, matching the slice-1 column contract. `table` and
        // `state` are SQL reserved words, so they are quoted in the DDL (and the hook must
        // quote them via the dialect on every fragment).
        await Exec(
            """
            CREATE TABLE pending_changes (
                id               INTEGER PRIMARY KEY,
                "table"          TEXT NOT NULL,
                op               TEXT NOT NULL,
                intended_payload TEXT NOT NULL,
                requester        TEXT NULL,
                tenant           TEXT NULL,
                requester_context TEXT NULL,
                "state"          TEXT NOT NULL,
                approver         TEXT NULL,
                decided_at       TEXT NULL,
                reason           TEXT NULL
            )
            """);

        _model = await new DbModelLoader(
            new SqliteDbConnFactory(ConnString), new MetadataLoader(Rules)).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string table, string where)
    {
        await using var cmd = new SqliteCommand($"SELECT COUNT(*) FROM {table} WHERE {where}", _keepAlive);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private sealed record PendingRow(
        string Table, string Op, string Payload, string? Requester, string? Tenant, string State,
        string? RequesterContext);

    private async Task<List<PendingRow>> PendingRowsAsync()
    {
        var rows = new List<PendingRow>();
        await using var cmd = new SqliteCommand(
            "SELECT \"table\", op, intended_payload, requester, tenant, \"state\", requester_context FROM pending_changes ORDER BY id",
            _keepAlive);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(new PendingRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        return rows;
    }

    private static Dictionary<string, JsonElement> Payload(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static IDictionary<string, object?> TenantContext(int tenantId) =>
        new Dictionary<string, object?> { ["tenant_id"] = tenantId };

    /// <summary>
    /// Builds a single-row/batch intent executor wired with the built-in security/audit
    /// transformer chain (so tenant isolation applies) AND the approval intercept hook,
    /// exactly as the hosted registration composes them.
    /// </summary>
    private static MutationIntentExecutor BuildExecutor(bool secondEndpoint = false, string[]? rules = null)
    {
        rules ??= Rules;
        var pathCache = new PathCache<Inputs>();
        foreach (var path in secondEndpoint ? new[] { EndpointPath, "/other" } : new[] { EndpointPath })
            pathCache.AddLoader(path, async () =>
            {
                var factory = new SqliteDbConnFactory(ConnString);
                var model = await new DbModelLoader(factory, new MetadataLoader(rules)).LoadAsync();
                return new Inputs(new Dictionary<string, object?>
                {
                    ["model"] = model,
                    ["connFactory"] = factory,
                });
            });

        var services = BuildHookProvider();
        return new MutationIntentExecutor(pathCache, BuiltInTransformers(), services);
    }

    // The built-in security/audit transformer chain the server auto-prepends, so tenant
    // isolation shapes the intent BEFORE the approval gate serializes it.
    private static IMutationTransformers BuiltInTransformers() => new MutationTransformersWrap
    {
        Transformers = new IMutationTransformer[]
        {
            new PolicyMutationTransformer(),
            new StateMachineMutationTransformer(),
            new EnumValueMutationTransformer(),
            new SoftDeleteMutationTransformer(),
            new TenantMutationTransformer(),
            new AuditMutationTransformer(),
            new ConcurrencyMutationTransformer(),
            new EncryptOnWriteMutationTransformer(),
        },
    };

    // The before-commit hook composite, built from every registered hook exactly as the
    // host DI does — here the single approval intercept hook.
    private static ServiceProvider BuildHookProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(KeyManager);
        services.AddSingleton<IBeforeCommitMutationHook, ApprovalInterceptMutationHook>();
        services.AddSingleton(sp => new BeforeCommitMutationHooks(
            sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Insert_OnGatedTable_EnqueuesExactlyOnePendingChange_AndChangesNoTargetRow()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "gated-insert", ["tenant_id"] = 1 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        // The gate vetoes the write, surfaced as an execution error saying the change is
        // pending approval — never reported as success-as-applied.
        await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");

        // ZERO rows added to the target table (only the seed remains), EXACTLY ONE pending row.
        (await CountAsync("orders", "1 = 1")).Should().Be(1, "the gated insert never reached the target table");
        (await CountAsync("orders", "name = 'gated-insert'")).Should().Be(0);

        var pending = await PendingRowsAsync();
        pending.Should().ContainSingle();
        pending[0].Table.Should().Be("main.orders");
        pending[0].Op.Should().Be("insert");
        pending[0].State.Should().Be(PendingChangeStore.StatePending);
    }

    // ---- criterion 2: every single-row verb enqueues rather than applies ----

    [Fact]
    public async Task Update_OnGatedTable_Enqueues_AndChangesNoTargetRow()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "renamed" },
            PrimaryKey = new object?[] { 10 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");
        (await CountAsync("orders", "id = 10 AND name = 'seed-order'")).Should().Be(1, "the update never applied");
        (await CountAsync("orders", "name = 'renamed'")).Should().Be(0);

        var pending = await PendingRowsAsync();
        pending.Should().ContainSingle();
        pending[0].Op.Should().Be("update");
    }

    [Fact]
    public async Task Delete_OnGatedTable_Enqueues_AndRemovesNoTargetRow()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 10 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");
        (await CountAsync("orders", "id = 10")).Should().Be(1, "the delete never applied");

        var pending = await PendingRowsAsync();
        pending.Should().ContainSingle();
        pending[0].Op.Should().Be("delete", "approval authorization and replay retain the caller's logical delete action");
    }

    [Fact]
    public async Task Batch_OnGatedTable_EnqueuesEachAction_AndAppliesNone()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "orders",
            Actions = new[]
            {
                new MutationBatchAction(MutationIntentAction.Insert,
                    new Dictionary<string, object?> { ["name"] = "batch-a", ["tenant_id"] = 1 }),
                new MutationBatchAction(MutationIntentAction.Insert,
                    new Dictionary<string, object?> { ["name"] = "batch-b", ["tenant_id"] = 1 }),
            },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");
        // No rows applied (only the seed remains); one pending row PER action.
        (await CountAsync("orders", "1 = 1")).Should().Be(1, "no batch action reached the target table");
        var pending = await PendingRowsAsync();
        pending.Should().HaveCount(2, "each batch action enqueues its own pending change");
        pending.Should().OnlyContain(p => p.Op == "insert" && p.State == PendingChangeStore.StatePending);
    }

    /// <summary>
    /// H3: the per-action hook state must NOT leak between the actions of one batch. A batch
    /// whose FIRST action is a delete on a soft-delete table sets the logical mutation type
    /// (Delete, retained because the transformer rewrites the physical verb to Update); with a
    /// batch-wide state bag that value survived into the NEXT action, so a following UPDATE was
    /// enqueued as <c>op='delete'</c> and approving it soft-deleted the row the caller asked to
    /// rename. The fixture needs BOTH verbs in ONE batch on a gated soft-delete table — a
    /// single-verb batch cannot manifest the leak.
    /// </summary>
    [Fact]
    public async Task Batch_DeleteThenUpdate_OnGatedSoftDeleteTable_RecordsEachActionsOwnOp()
    {
        await Exec("INSERT INTO orders(id, tenant_id, name) VALUES (11, 1, 'rename-target')");
        var executor = BuildExecutor();

        var act = () => executor.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "orders",
            Actions = new[]
            {
                new MutationBatchAction(MutationIntentAction.Delete,
                    new Dictionary<string, object?> { ["id"] = 10 }),
                new MutationBatchAction(MutationIntentAction.Update,
                    new Dictionary<string, object?> { ["id"] = 11, ["name"] = "renamed" }),
            },
            UserContext = RequesterContext(),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");

        var pending = await PendingRowsAsync();
        pending.Should().HaveCount(2, "each batch action enqueues its own pending change");
        pending[0].Op.Should().Be("delete");
        pending[1].Op.Should().Be("update",
            "the preceding delete's logical mutation type must not leak into the next action's pending row");

        // And the leak is destructive, not cosmetic: approving the update must UPDATE row 11,
        // never soft-delete it.
        var approved = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"2\") }", ApproverContext("bob", "manager"));
        approved.Errors.Should().BeNullOrEmpty();
        (await CountAsync("orders", "id = 11 AND name = 'renamed' AND deleted_at IS NULL")).Should().Be(1,
            "the approved update renames row 11 instead of destroying it");
    }

    [Fact]
    public async Task TreeSync_OnGatedTable_EnqueuesEveryNode_AndAppliesNone()
    {
        // A nested sync of two gated tables (blogs + posts): every node diverts, so nothing
        // is applied to either table and one pending row lands per node.
        var result = await ExecuteGraphQlAsync(
            "mutation { blogs(sync: { name: \"B\", posts: [ { title: \"first\" } ] }) }");

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Single().Message.Should().Contain("pending approval");
        (await CountAsync("blogs", "1 = 1")).Should().Be(0, "no gated tree node reached the target table");
        (await CountAsync("posts", "1 = 1")).Should().Be(0);

        var pending = await PendingRowsAsync();
        pending.Should().HaveCount(2, "the blog and its post each enqueue a pending change");
        pending.Select(p => p.Table).Should().BeEquivalentTo(new[] { "main.blogs", "main.posts" });
    }

    [Fact]
    public async Task TreeSync_MixedGatedAndUngatedNodes_CommitsUngatedNode_AndQueuesGatedNode()
    {
        // Approval is a divert, not a transaction veto: an ungated parent can commit while
        // its gated child is queued. Pin this intentionally so callers use a fully gated tree
        // when they require all-or-nothing approval semantics.
        var factory = new SqliteDbConnFactory(ConnString);
        var services = BuildHookProvider();
        var executor = new TreeSyncExecutor(factory.Dialect);
        var ungatedBlog = _model.GetTableFromDbName("ungated_blogs");
        var gatedPost = _model.GetTableFromDbName("gated_posts");
        var parent = new TreeSyncOperation
        {
            Table = ungatedBlog,
            OperationType = TreeSyncOperationType.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "applied-parent" },
            Depth = 0,
        };
        var child = new TreeSyncOperation
        {
            Table = gatedPost,
            OperationType = TreeSyncOperationType.Insert,
            Data = new Dictionary<string, object?> { ["title"] = "queued-child" },
            ForeignKeyAssignments = new Dictionary<string, string> { ["blog_id"] = ungatedBlog.GraphQlName },
            ParentInstanceId = parent.InstanceId,
            Depth = 1,
        };

        var act = () => executor.ExecuteAsync(
            new[] { parent, child }, factory, new MutationTransformersWrap
            {
                Transformers = Array.Empty<IMutationTransformer>(),
            }, _model, new Dictionary<string, object?>(), services);

        await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*pending approval*");
        (await CountAsync("ungated_blogs", "name = 'applied-parent'")).Should().Be(1);
        (await CountAsync("gated_posts", "title = 'queued-child'")).Should().Be(0);
        var pending = await PendingRowsAsync();
        pending.Should().ContainSingle(p => p.Table == "main.gated_posts" && p.Op == "insert");
        Payload(pending.Single().Payload)["blog_id"].GetInt64().Should().BeGreaterThan(0,
            "the queued child retains the resolved FK of the committed ungated parent");
    }

    [Theory]
    [InlineData("")]
    [InlineData(", blog_id: 5")]
    public async Task Save_OfAnUngatedChildUnderAGatedNewParent_IsRefusedWhole(string callerKey)
    {
        // The parent's insert goes to the queue, so the child has no parent to belong to. The key
        // the caller wrote is not one either.
        await Exec("INSERT INTO blogs (id, name) VALUES (5, 'existing')");

        var result = await ExecuteGraphQlAsync(
            $"mutation {{ blogs(save: {{ name: \"B\", ungated_posts: [{{ title: \"first\"{callerKey} }}] }}) }}");

        result.Errors.Should().ContainSingle().Which.Message.Should().Be(TreeSyncExecutor.UnwrittenParentMessage);
        (await CountAsync("ungated_posts", "1 = 1")).Should().Be(0, "no child row is committed");
        (await PendingRowsAsync()).Should().BeEmpty("the tree rolls back whole, the queued parent included");
    }

    /// <summary>
    /// The caller gives the new parent its key, free or already taken. Its insert is queued all the
    /// same, so the child is not written under that key: not under a blog nobody approved, and not
    /// under the one that already has the id.
    /// </summary>
    [Theory]
    [InlineData("save: { _op: insert, id: 77, name: \"B\", ungated_posts: [{ title: \"first\" }] }")]
    [InlineData("save: { _op: insert, id: 5, name: \"B\", ungated_posts: [{ title: \"first\" }] }")]
    [InlineData("sync: { id: 77, name: \"B\", ungated_posts: [{ title: \"first\" }] }")]
    public async Task AnUngatedChildUnderAGatedNewParentWithItsOwnKey_IsRefusedWhole(string write)
    {
        await Exec("INSERT INTO blogs (id, name) VALUES (5, 'existing')");

        var result = await ExecuteGraphQlAsync($"mutation {{ blogs({write}) }}");

        result.Errors.Should().ContainSingle().Which.Message.Should().Be(TreeSyncExecutor.UnwrittenParentMessage);
        (await CountAsync("ungated_posts", "1 = 1")).Should().Be(0, "no child row is committed");
        (await PendingRowsAsync()).Should().BeEmpty("the tree rolls back whole, the queued parent included");
    }

    [Fact]
    public async Task AGatedChildUnderAGatedNewParentWithItsOwnKey_IsQueuedUnderThatKey()
    {
        var result = await ExecuteGraphQlAsync(
            "mutation { blogs(save: { _op: insert, id: 77, name: \"B\", posts: [{ title: \"first\" }] }) }");

        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("pending approval");
        var post = (await PendingRowsAsync()).Should().ContainSingle(p => p.Table == "main.posts").Which;
        Payload(post.Payload)["blog_id"].GetInt64().Should().Be(77);
    }

    /// <summary>Control: no gate, so the child is written under the key the caller gave its parent.</summary>
    [Fact]
    public async Task AChildUnderAnUngatedNewParentWithItsOwnKey_IsWrittenUnderThatKey()
    {
        var result = await ExecuteGraphQlAsync(
            "mutation { ungated_blogs(save: { _op: insert, id: 77, name: \"B\", gated_posts: [{ title: \"first\" }] }) }");

        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("pending approval");
        (await CountAsync("ungated_blogs", "id = 77")).Should().Be(1);
        Payload((await PendingRowsAsync()).Should().ContainSingle().Which.Payload)["blog_id"].GetInt64().Should().Be(77);
    }

    [Fact]
    public async Task TreeSync_ChildOfAGatedParent_NeverTakesAnotherParentsKey()
    {
        // blogs 5 is written by the same tree, so its key is known by table name; the child belongs
        // under the diverted insert, not under it. Manually built ops carry a forged key too.
        await Exec("INSERT INTO blogs (id, name) VALUES (5, 'existing')");
        var factory = new SqliteDbConnFactory(ConnString);
        var blogs = _model.GetTableFromDbName("blogs");
        var sibling = new TreeSyncOperation
        {
            Table = blogs, OperationType = TreeSyncOperationType.Update, Depth = 0,
            Data = new Dictionary<string, object?> { ["id"] = 5, ["name"] = "renamed" },
        };
        var parent = new TreeSyncOperation
        {
            Table = blogs, OperationType = TreeSyncOperationType.Insert, Depth = 0,
            Data = new Dictionary<string, object?> { ["name"] = "diverted" },
        };
        var child = new TreeSyncOperation
        {
            Table = _model.GetTableFromDbName("ungated_posts"), OperationType = TreeSyncOperationType.Insert, Depth = 1,
            Data = new Dictionary<string, object?> { ["title"] = "orphan", ["blog_id"] = 5 },
            ForeignKeyAssignments = new Dictionary<string, string> { ["blog_id"] = blogs.GraphQlName },
            ParentInstanceId = parent.InstanceId,
        };

        var act = () => new TreeSyncExecutor(factory.Dialect).ExecuteAsync(
            new[] { sibling, parent, child }, factory,
            new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() },
            _model, new Dictionary<string, object?>(), BuildHookProvider());

        (await act.Should().ThrowAsync<BifrostExecutionError>()).Which.Message.Should().Be(TreeSyncExecutor.UnwrittenParentMessage);
        (await CountAsync("ungated_posts", "1 = 1")).Should().Be(0);
    }

    // ---- criterion 3: enqueued payload is the POST-transformer scoped intent ----

    [Fact]
    public async Task EnqueuedPayload_CarriesTheScopedIntent_NotRawClientInput()
    {
        var executor = BuildExecutor();

        // The caller tries to plant the row in tenant 999; the tenant transformer pins it to
        // the caller's tenant (1) BEFORE the gate serializes it, so the enqueued payload can
        // never carry the out-of-scope value a slice-3 replay would otherwise resurrect.
        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "scoped", ["tenant_id"] = 999 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>();

        var pending = await PendingRowsAsync();
        pending.Should().ContainSingle();
        var payload = Payload(pending[0].Payload);
        payload["tenant_id"].GetInt32().Should().Be(1, "the payload carries the pinned tenant, not the client's 999");
        payload["name"].GetString().Should().Be("scoped");
    }

    // ---- criterion 4: requester + tenant captured from the caller's context ----

    [Fact]
    public async Task EnqueuedPending_CarriesRequesterAndTenant_FromUserContext()
    {
        var executor = BuildExecutor();

        var context = TenantContext(1);
        context["user_id"] = "alice"; // resolved by the root user-audit-key

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "who", ["tenant_id"] = 1 },
            UserContext = context,
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>();

        var pending = await PendingRowsAsync();
        pending.Should().ContainSingle();
        pending[0].Requester.Should().Be("alice", "the requester is the caller, not the approver");
        pending[0].Tenant.Should().Be("1", "the requester's tenant is persisted for replay scoping");
    }

    // ---- regression: an AUTHENTICATED caller's context carries a raw ClaimsPrincipal ----

    [Fact]
    public async Task EnqueuedPending_FromAuthenticatedPrincipalContext_Succeeds_AndProjectsPlainRequesterContext()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "principal", ["tenant_id"] = 1 },
            UserContext = PrincipalRequesterContext(),
            Endpoint = EndpointPath,
        });

        // The gate must DIVERT (pending approval), not fail on serializing the principal.
        var thrown = await act.Should().ThrowAsync<BifrostExecutionError>();
        thrown.Which.ErrorCode.Should().Be(ApprovalInterceptMutationHook.PendingApprovalCode,
            "an authenticated caller's gated write must divert, not fail on requester-context serialization");

        var pending = await PendingRowsAsync();
        pending.Should().ContainSingle();
        pending[0].Requester.Should().Be("alice");

        var requesterContext = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            pending[0].RequesterContext!)!;
        requesterContext.Keys.Should().BeEquivalentTo(new[] { "user_id", "roles", "tenant_id" },
            "only the fields the replay consumes are persisted");
        requesterContext["user_id"].GetString().Should().Be("alice");
        requesterContext["tenant_id"].GetInt64().Should().Be(1);
        requesterContext["roles"].EnumerateArray().Select(role => role.GetString())
            .Should().BeEquivalentTo(new[] { "requester" });
        pending[0].RequesterContext.Should().NotContain("alice@example.com",
            "claim PII outside the replay contract must not be persisted");
        pending[0].RequesterContext.Should().NotContain("Claims",
            "the raw principal must never be serialized into the store");
    }

    [Fact]
    public async Task GraphQlApprove_ReplaysChangeEnqueuedByAuthenticatedPrincipalCaller()
    {
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "principal-approved", PrincipalRequesterContext());

        var approver = ApproverContext("bob", "manager");
        var approved = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", approver);

        approved.Errors.Should().BeNullOrEmpty();
        (await CountAsync("orders", "name = 'principal-approved' AND tenant_id = 1")).Should().Be(1,
            "the replay runs under the persisted REQUESTER tenant, not the approver's");
        (await CountAsync("orders", "name = 'principal-approved' AND created_by = 'alice'")).Should().Be(1,
            "the requester authored the row; the approver is recorded on the pending change");
        (await CountAsync("pending_changes", "\"state\" = 'approved' AND approver = 'bob'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_ReplaysPermissionOnlyRequesterScope()
    {
        // scoped_orders carries a GRANT-QUALIFIED row scope (policy-row-scope-roles: member)
        // and NO tenant-filter, so the requester's `member` grant is the only thing that
        // narrows an approved update to their own tenant. The requester holds that grant as a
        // PERMISSION and carries no roles at all, so a replay identity projected from roles
        // alone is grant-less, RowScopeApplies is false, and the update runs unscoped across
        // both tenants' rows. An INSERT cannot manifest this: BuildRowScopeFilter returns null
        // for a create, which is what made the previous version of this fact vacuous.
        await Exec("INSERT INTO scoped_orders(id, tenant_id, name) VALUES (1, 1, 'mine'), (2, 2, 'theirs')");

        var executor = BuildExecutor();
        var requester = TenantContext(1);
        requester["user_id"] = "alice";
        requester["permissions"] = new[] { "member" };

        Func<Task> enqueueCrossTenant = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "scoped_orders", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "cross-tenant" },
            PrimaryKey = new object?[] { 2 },
            UserContext = requester, Endpoint = EndpointPath,
        });
        await enqueueCrossTenant.Should().ThrowAsync<BifrostExecutionError>();

        Func<Task> enqueueOwnTenant = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "scoped_orders", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "in-scope" },
            PrimaryKey = new object?[] { 1 },
            UserContext = requester, Endpoint = EndpointPath,
        });
        await enqueueOwnTenant.Should().ThrowAsync<BifrostExecutionError>();

        var approver = ApproverContext("bob", "manager");
        AssertWroteNoRow(await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", approver));
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending' AND approver IS NULL AND decided_at IS NULL"))
            .Should().Be(1, "nothing was written, so nothing was approved");
        (await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"2\") }", approver))
            .Errors.Should().BeNullOrEmpty();

        (await CountAsync("scoped_orders", "id = 2 AND name = 'theirs'")).Should().Be(1,
            "the replay runs under the requester's PERMISSION-borne row scope, so tenant 2's row is unreachable");
        (await CountAsync("scoped_orders", "name = 'cross-tenant'")).Should().Be(0,
            "no row outside the requester's tenant may be rewritten by the approved replay");
        (await CountAsync("scoped_orders", "id = 1 AND name = 'in-scope'")).Should().Be(1,
            "the requester's own row stays in scope, so the projection narrows the replay rather than blocking it");
    }

    [Fact]
    public async Task GraphQlApprove_SelfApprover_IsDenied_AndLeavesChangePending()
    {
        var executor = BuildExecutor();
        var alice = ApproverContext("alice", "manager");
        await EnqueueAsync(executor, "self-denied", alice);

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", alice);

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Single().Message.Should().Contain("cannot approve their own");
        (await CountAsync("orders", "name = 'self-denied'")).Should().Be(0);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_SelfApprover_IsDenied_WhenUserAuditKeyNamesAnotherClaim()
    {
        // The audit actor claim (email) differs from the policy subject (user_id). The four-eyes
        // check must compare one identity source, so the requester still cannot approve.
        var rules = Rules.Select(rule => rule == ":root { user-audit-key: user_id }"
            ? ":root { user-audit-key: email }" : rule).ToArray();
        rules.Should().Contain(":root { user-audit-key: email }");
        var model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(rules)).LoadAsync();
        var executor = BuildExecutor(rules: rules);
        var alice = ApproverContext("a-123", "manager");
        alice["email"] = "alice@example.com";
        await EnqueueAsync(executor, "self-denied-email", alice);

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", alice,
            mutations: executor, model: model);

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Single().Message.Should().Contain("cannot approve their own");
        (await CountAsync("orders", "name = 'self-denied-email'")).Should().Be(0);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_RowWithoutRequester_IsRefused_AndLeavesChangePending()
    {
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "no-requester", RequesterContext());
        await Exec("UPDATE pending_changes SET requester = NULL WHERE id = 1");

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }",
            ApproverContext("bob", "manager"));

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Single().Message.Should().Contain("missing its requester identity");
        (await CountAsync("orders", "name = 'no-requester'")).Should().Be(0);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_DeleteDeniedByPolicy_StaysPendingDespiteSoftDeleteRewrite()
    {
        var executor = BuildExecutor();
        Func<Task> enqueue = async () => await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Delete, Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 10 }, UserContext = RequesterContext(), Endpoint = EndpointPath,
        });
        await enqueue.Should().ThrowAsync<BifrostExecutionError>();

        ((DbTable)_model.GetTableFromDbName("orders")).Metadata["policy-actions"] = "read,update";
        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager"));

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Single().Message.Should().Contain("not authorized to approve");
        (await CountAsync("orders", "id = 10 AND deleted_at IS NULL")).Should().Be(1);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_CallerWithoutApproverRole_IsDenied_AndLeavesChangePending()
    {
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "role-denied", RequesterContext());

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "requester"));

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Single().Message.Should().Contain("not an approval-role holder");
        (await CountAsync("orders", "name = 'role-denied'")).Should().Be(0);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_UnevaluablePolicy_IsDenied_AndLeavesChangePending()
    {
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "policy-denied", RequesterContext());
        ((DbTable)_model.GetTableFromDbName("orders")).Metadata["policy-actions"] = "invalid";

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager"));

        result.Errors.Should().NotBeNullOrEmpty();
        result.Errors!.Single().Message.Should().Contain("policy could not be evaluated");
        (await CountAsync("orders", "name = 'policy-denied'")).Should().Be(0);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_OfAQueuedNull_EmptiesTheBlindIndexToo()
    {
        await Exec("UPDATE orders SET secret = 'stored', secret_bidx = 'stored-index' WHERE id = 10");
        Func<Task> enqueue = async () => await BuildExecutor().ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Update, Data = new Dictionary<string, object?> { ["secret"] = null },
            PrimaryKey = new object?[] { 10 }, UserContext = RequesterContext(), Endpoint = EndpointPath,
        });
        await enqueue.Should().ThrowAsync<BifrostExecutionError>();
        // The replay derives the index column itself, so a payload that names only the source is enough.
        await Exec("UPDATE pending_changes SET intended_payload = json_remove(intended_payload, '$.secret_bidx')");

        (await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager")))
            .Errors.Should().BeNullOrEmpty();

        (await ReadSecretAsync("seed-order")).Should().Be(((string?)null, (string?)null));
    }

    [Fact]
    public async Task GraphQlApprove_ReplaysEncryptionAndSoftDeleteTransformers()
    {
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "encrypted", RequesterContext(), secret: "approval-secret");
        var approver = ApproverContext("bob", "manager");

        (await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", approver)).Errors.Should().BeNullOrEmpty();
        var (secret, blindIndex) = await ReadSecretAsync("encrypted");
        secret.Should().NotBe("approval-secret");
        FieldCipher.Decrypt((await KeyManager.GetDataKeyAsync("config:approval")), secret!, CryptoAad.Build("main", "orders", "secret"))
            .Should().Be("approval-secret", "approved replay preserves the queued ciphertext for normal one-decrypt reads");
        blindIndex.Should().Be(BlindIndexComputer.Compute(
            (await KeyManager.GetBlindIndexKeyAsync("config:approval", CryptoAad.Build("main", "orders", "secret"))), "approval-secret"));

        Func<Task> enqueueDelete = async () => await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Delete, Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 11 }, UserContext = RequesterContext(), Endpoint = EndpointPath,
        });
        await enqueueDelete.Should().ThrowAsync<BifrostExecutionError>();
        (await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"2\") }", approver)).Errors.Should().BeNullOrEmpty();
        (await CountAsync("orders", "id = 11 AND deleted_at IS NOT NULL")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_OnAMultiEndpointHost_ReplaysOnItsOwnEndpointByQualifiedName()
    {
        // Two endpoints: an intent with no Endpoint is refused by the executor, so a replay that
        // drops the request's endpoint leaves every change pending on a multi-database host. The
        // target must also travel schema-qualified, or a same-named table in another schema is
        // ambiguous and the replay fails.
        var executor = BuildExecutor(secondEndpoint: true);
        await EnqueueAsync(executor, "routed", RequesterContext());
        var recording = new RecordingMutationExecutor(executor);

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }",
            ApproverContext("bob", "manager"), mutations: recording);

        result.Errors.Should().BeNullOrEmpty();
        recording.Intents.Should().ContainSingle();
        recording.Intents[0].Table.Should().Be("main.orders");
        recording.Intents[0].Endpoint.Should().Be(EndpointPath);
        (await CountAsync("orders", "name = 'routed'")).Should().Be(1);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'approved'")).Should().Be(1);
    }

    private sealed class RecordingMutationExecutor(IMutationIntentExecutor inner) : IMutationIntentExecutor
    {
        public List<MutationIntent> Intents { get; } = new();

        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            Intents.Add(intent);
            return inner.ExecuteAsync(intent, cancellationToken);
        }

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
            => inner.ExecuteBatchAsync(intent, cancellationToken);
    }

    [Fact]
    public async Task ExpiredPendingChange_CannotBeApproved_AndUsesTheGuardedTransition()
    {
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "expired", RequesterContext());
        var service = new ApprovalDecisionService(_model, new SqliteDbConnFactory(ConnString), executor);

        await service.ExpireAsync(1, "approval window elapsed", CancellationToken.None);

        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'expired' AND reason = 'approval window elapsed'")).Should().Be(1);
        var approval = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager"));
        approval.Errors.Should().NotBeNullOrEmpty();
        approval.Errors!.Single().Message.Should().Contain("already been decided");
        (await CountAsync("orders", "name = 'expired'")).Should().Be(0);
    }

    [Fact]
    public async Task GraphQlApprove_ReplayFailure_RollsBackTargetAndPendingTransition()
    {
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "seed-order", RequesterContext());

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager"));

        result.Errors.Should().NotBeNullOrEmpty();
        (await CountAsync("orders", "name = 'seed-order'")).Should().Be(1, "the failed replay cannot insert a second target row");
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1, "the failed replay rolls back the approval transition");
    }

    /// <summary>What an approver's client gets for a replay that wrote no row, whatever the reason.</summary>
    private static void AssertWroteNoRow(ExecutionResult result)
    {
        var error = result.Errors.Should().ContainSingle().Which;
        error.Code.Should().Be("CONFLICT");
        error.Message.Should().Be(
            "The change wrote no row, so it was not applied and is still pending. Its row may be gone, changed since " +
            "the request, or out of the requester's reach. Reject the change, or approve it again once the row can be written.");
    }

    [Fact]
    public async Task GraphQlApprove_OfAnUpdateWhoseRowIsGone_AnswersConflict_AndTheChangeCanStillBeRejected()
    {
        var executor = BuildExecutor();
        Func<Task> enqueue = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Update, PrimaryKey = new object?[] { 10 },
            Data = new Dictionary<string, object?> { ["name"] = "renamed" },
            UserContext = RequesterContext(), Endpoint = EndpointPath,
        });
        await enqueue.Should().ThrowAsync<BifrostExecutionError>();
        await Exec("DELETE FROM orders WHERE id = 10");

        AssertWroteNoRow(await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager")));

        (await CountAsync("pending_changes", "\"state\" = 'pending' AND approver IS NULL AND decided_at IS NULL")).Should().Be(1);
        (await ExecuteGraphQlAsync("mutation { reject(pendingChangeId: \"1\", reason: \"row deleted\") }", ApproverContext("bob", "manager")))
            .Errors.Should().BeNullOrEmpty();
        (await CountAsync("pending_changes", "\"state\" = 'rejected' AND reason = 'row deleted'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_OfOneNodeOfANestedSave_WhoseRowIsGone_LeavesThatNodePending()
    {
        await Exec("INSERT INTO blogs (id, name) VALUES (1, 'B')");
        await Exec("INSERT INTO posts (id, blog_id, title) VALUES (1, 1, 'first')");
        var queued = await ExecuteGraphQlAsync(
            "mutation { blogs(sync: { id: 1, name: \"B2\", posts: [ { id: 1, title: \"edited\" } ] }) }", RequesterContext());
        queued.Errors!.Single().Message.Should().Contain("pending approval");
        (await PendingRowsAsync()).Select(p => (p.Table, p.Op)).Should().Equal(("main.blogs", "update"), ("main.posts", "update"));
        await Exec("DELETE FROM posts");
        var approver = ApproverContext("bob", "manager");

        AssertWroteNoRow(await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"2\") }", approver));
        (await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", approver)).Errors.Should().BeNullOrEmpty();

        (await PendingRowsAsync()).Select(p => p.State).Should().Equal("approved", "pending");
        (await CountAsync("blogs", "name = 'B2'")).Should().Be(1);
    }

    /// <summary>
    /// The built-in executor always reports a count. One a host put in place may not: null is
    /// not success, and since it may have committed the stamp the text does not claim "pending".
    /// </summary>
    [Fact]
    public async Task GraphQlApprove_ByAnExecutorThatReportsNoCount_IsNotAnsweredAsDone()
    {
        await EnqueueAsync(BuildExecutor(), "uncounted", RequesterContext());
        var uncounted = Substitute.For<IMutationIntentExecutor>();
        uncounted.ExecuteAsync(default!, default).ReturnsForAnyArgs(new MutationIntentResult { Value = 11 });

        var result = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }",
            ApproverContext("bob", "manager"), mutations: uncounted);

        var error = result.Errors.Should().ContainSingle().Which;
        error.Message.Should().Be("The approval could not be confirmed: the write did not report whether it changed a row. " +
            "Check the row and the pending change before deciding again.");
        await uncounted.ReceivedWithAnyArgs(1).ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task RejectAsync_RecordsApproverAndReason_WithoutWritingThroughTheMutationPipeline()
    {
        // The store takes no write from any mutation path, so a decision cannot go through one:
        // it records the transition itself, guarded on the row still being pending.
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "pipeline-rejected", RequesterContext());
        var mutations = Substitute.For<IMutationIntentExecutor>();
        var service = new ApprovalDecisionService(_model, new SqliteDbConnFactory(ConnString), mutations);

        await service.RejectAsync(1, "duplicate", ApproverContext("bob", "manager"));

        await mutations.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        (await CountAsync("pending_changes",
            "id = 1 AND \"state\" = 'rejected' AND approver = 'bob' AND reason = 'duplicate' AND decided_at IS NOT NULL"))
            .Should().Be(1);

        Func<Task> again = () => service.RejectAsync(1, "twice", ApproverContext("bob", "manager"));
        await again.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*already been decided*");
    }

    // ---- the store is written only by the approval module, never through a mutation path ----

    [Fact]
    public async Task TheStore_IsTheApprovalQueue_WhenEveryGatedTableIsHidden()
    {
        var rules = Rules.Append(
            "main.orders, main.scoped_orders, main.blogs, main.posts, main.gated_posts { visibility: hidden }").ToArray();
        var model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(rules)).LoadAsync();
        var store = model.Tables.Single(t => t.DbName == PendingChangeStore.TableName);

        PendingChangeStore.IsApprovalQueue(model, store).Should().BeTrue();
        var write = () => TableMutationPipeline.GuardNotHistoryTarget(store, model);
        write.Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    [Fact]
    public async Task StoreWrites_ThroughGraphQlOrTheIntentSeam_AreRefused_AndChangeNothing()
    {
        // Before the fix the store was an ordinary published table: any caller could insert a
        // forged change (choosing its requester identity) or mark a change approved directly.
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "store-guarded", RequesterContext());
        var caller = ApproverContext("mallory", "manager");

        var update = await ExecuteGraphQlAsync(
            "mutation { pending_changes(update: { id: 1, state: \"approved\", approver: \"mallory\" }) }", caller);
        var insert = await ExecuteGraphQlAsync(
            """
            mutation { pending_changes(insert: { table: "main.orders", op: "insert",
              intended_payload: "{\"name\":\"forged\",\"tenant_id\":1}", requester: "alice", tenant: "1",
              requester_context: "{\"user_id\":\"alice\",\"tenant_id\":1}", state: "pending" }) }
            """, caller);
        Func<Task> delete = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = PendingChangeStore.TableName, Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(), PrimaryKey = new object?[] { 1 },
            UserContext = caller, Endpoint = EndpointPath,
        });

        update.Errors.Should().ContainSingle().Which.Message.Should().Contain("approval queue");
        insert.Errors.Should().ContainSingle().Which.Message.Should().Contain("approval queue");
        (await delete.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await PendingRowsAsync()).Should().ContainSingle()
            .Which.State.Should().Be(PendingChangeStore.StatePending);
        (await CountAsync("pending_changes", "approver IS NULL")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprovalMutations_ReplayUnderRequesterContext_AndRejectWithoutWriting()
    {
        var executor = BuildExecutor();
        var requester = TenantContext(1);
        requester["user_id"] = "alice";
        requester["roles"] = new[] { "requester" };

        Func<Task> enqueueApproved = async () => await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "approved", ["tenant_id"] = 999 },
            UserContext = requester,
            Endpoint = EndpointPath,
        });
        await enqueueApproved.Should().ThrowAsync<BifrostExecutionError>();

        var approver = TenantContext(1);
        approver["user_id"] = "bob";
        approver["roles"] = new[] { "manager" };
        var approved = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", approver);
        approved.Errors.Should().BeNullOrEmpty();
        (await CountAsync("orders", "name = 'approved' AND tenant_id = 1")).Should().Be(1,
            "the replay uses the persisted, pinned requester tenant, not the client's 999");
        (await CountAsync("orders", "name = 'approved' AND created_by = 'alice' AND updated_by = 'alice'")).Should().Be(1,
            "the approved replay keeps the requester as the audit actor, not the approver");
        (await CountAsync("pending_changes", "\"state\" = 'approved' AND approver = 'bob'")).Should().Be(1);

        Func<Task> enqueueRejected = async () => await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "rejected", ["tenant_id"] = 1 },
            UserContext = requester,
            Endpoint = EndpointPath,
        });
        await enqueueRejected.Should().ThrowAsync<BifrostExecutionError>();

        var rejected = await ExecuteGraphQlAsync("mutation { reject(pendingChangeId: \"2\", reason: \"duplicate\") }", approver);
        rejected.Errors.Should().BeNullOrEmpty();
        (await CountAsync("orders", "name = 'rejected'")).Should().Be(0, "rejection never replays data");
        (await CountAsync("pending_changes", "\"state\" = 'rejected' AND approver = 'bob' AND reason = 'duplicate'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_ApprovedUpdate_StampsTheRequesterAsUpdatedBy()
    {
        // Before the fix the replay overrode the audit actor with the approver, so every
        // approved change read as authored by whoever approved it.
        var executor = BuildExecutor();
        Func<Task> enqueue = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "renamed-by-alice" },
            PrimaryKey = new object?[] { 10 }, UserContext = RequesterContext(), Endpoint = EndpointPath,
        });
        await enqueue.Should().ThrowAsync<BifrostExecutionError>();

        (await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager")))
            .Errors.Should().BeNullOrEmpty();

        (await CountAsync("orders", "id = 10 AND name = 'renamed-by-alice' AND updated_by = 'alice'")).Should().Be(1);
        (await CountAsync("pending_changes", "id = 1 AND approver = 'bob'")).Should().Be(1,
            "the approver is recorded on the decision, not on the data row");
    }

    /// <summary>
    /// The queue holds the declared spelling of a state, and a change queued in another one (by a
    /// version that kept the caller's) still stores the declared spelling when it is approved.
    /// </summary>
    [Fact]
    public async Task GraphQlApprove_OfAStateInAnotherCasing_StoresTheDeclaredSpelling()
    {
        await Exec("DROP TABLE IF EXISTS gated_invoices");
        await Exec("CREATE TABLE gated_invoices (id INTEGER PRIMARY KEY, status TEXT NOT NULL)");
        await Exec("INSERT INTO gated_invoices VALUES (1, 'Draft')");
        var rules = Rules.Append(
            "main.gated_invoices { approval: enabled; approver-role: manager; state-column: status; " +
            "initial-state: Draft; states: Draft,Sent; transitions: Draft->Sent }").ToArray();
        var model = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(rules)).LoadAsync();
        var executor = BuildExecutor(rules: rules);
        Func<Task> insert = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "gated_invoices", Action = MutationIntentAction.Insert, Endpoint = EndpointPath,
            Data = new Dictionary<string, object?> { ["id"] = 2, ["status"] = "DRAFT" }, UserContext = RequesterContext(),
        });
        Func<Task> update = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "gated_invoices", Action = MutationIntentAction.Update, Endpoint = EndpointPath,
            Data = new Dictionary<string, object?> { ["status"] = "SENT" }, PrimaryKey = new object?[] { 1 },
            UserContext = RequesterContext(),
        });
        await insert.Should().ThrowAsync<BifrostExecutionError>();
        await update.Should().ThrowAsync<BifrostExecutionError>();
        var queued = (await PendingRowsAsync()).Select(row => Payload(row.Payload)["status"].GetString()).ToList();

        await Exec("UPDATE pending_changes SET intended_payload = " +
                   "replace(replace(intended_payload, '\"Draft\"', '\"DRAFT\"'), '\"Sent\"', '\"SENT\"')");
        foreach (var id in new[] { 1, 2 })
            (await ExecuteGraphQlAsync($"mutation {{ approve(pendingChangeId: \"{id}\") }}",
                ApproverContext("bob", "manager"), mutations: executor, model: model)).Errors.Should().BeNullOrEmpty();

        (await CountAsync("gated_invoices", "(id = 1 AND status = 'Sent') OR (id = 2 AND status = 'Draft')")).Should().Be(2);
        queued.Should().Equal("Draft", "Sent");
    }

    // ---- tenant scoping: a change is decided only from inside its own tenant ----

    [Fact]
    public async Task GraphQlDecision_FromAnotherTenantOrNoTenant_AnswersNotFound_AndLeavesChangePending()
    {
        // Pending ids are sequential, so an approver in another tenant can name any change.
        // Before the fix bob in tenant 2 approved tenant 1's change: the replay ran under the
        // requester's identity, so nothing downstream noticed the decider was an outsider.
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "cross-tenant", RequesterContext());

        var outsider = ApproverContext("bob", "manager", tenantId: 2);
        var tenantless = new Dictionary<string, object?> { ["user_id"] = "carol", ["roles"] = new[] { "manager" } };
        var missing = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"999\") }", outsider);
        var notFound = missing.Errors!.Single().Message;

        foreach (var decider in new IDictionary<string, object?>[] { outsider, tenantless })
        {
            var approved = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", decider);
            var rejected = await ExecuteGraphQlAsync(
                "mutation { reject(pendingChangeId: \"1\", reason: \"not yours\") }", decider);

            approved.Errors.Should().ContainSingle().Which.Message.Should().Be(notFound,
                "another tenant's change must be indistinguishable from a missing one");
            rejected.Errors.Should().ContainSingle().Which.Message.Should().Be(notFound);
        }

        (await CountAsync("orders", "name = 'cross-tenant'")).Should().Be(0, "no outsider decision replays the write");
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending' AND approver IS NULL")).Should().Be(1);

        var insider = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager"));
        insider.Errors.Should().BeNullOrEmpty("an approver inside the change's tenant still decides it");
        (await CountAsync("orders", "name = 'cross-tenant' AND tenant_id = 1")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlDecision_RequesterlessRowFromAnotherTenant_AnswersNotFound()
    {
        // The tenant check runs before every other check. The missing-requester refusal ran
        // first, so an outsider could tell a requester-less row in another tenant from a
        // missing id. An insider still gets the specific refusal (the control).
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "requesterless", RequesterContext());
        await Exec("UPDATE pending_changes SET requester = NULL WHERE id = 1");
        var outsider = ApproverContext("bob", "manager", tenantId: 2);
        var notFound = (await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"999\") }", outsider))
            .Errors!.Single().Message;

        var approved = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }", outsider);
        var rejected = await ExecuteGraphQlAsync(
            "mutation { reject(pendingChangeId: \"1\", reason: \"not yours\") }", outsider);
        var insider = await ExecuteGraphQlAsync("mutation { approve(pendingChangeId: \"1\") }",
            ApproverContext("bob", "manager"));

        approved.Errors.Should().ContainSingle().Which.Message.Should().Be(notFound);
        rejected.Errors.Should().ContainSingle().Which.Message.Should().Be(notFound);
        insider.Errors.Should().ContainSingle().Which.Message.Should().Contain("missing its requester identity");
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlReject_BlankReason_AnswersAClientSafeRefusal_AndLeavesChangePending()
    {
        // The reason is client input: a blank one threw ArgumentException, which the GraphQL
        // layer does not surface as a Bifrost refusal.
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "blank-reason", RequesterContext());

        var result = await ExecuteGraphQlAsync(
            "mutation { reject(pendingChangeId: \"1\", reason: \"   \") }", ApproverContext("bob", "manager"));

        result.Errors.Should().ContainSingle().Which.Message.Should().Be("A rejection reason is required.");
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task GraphQlApprove_RowWhoseTenantDisagreesWithItsRequesterIdentity_IsRefused()
    {
        // A row the gate did not write (forged into the store before it was write-protected):
        // it claims tenant 2, so a tenant-2 approver may see it, but it replays as a tenant-1
        // requester. Deciding it would let tenant 2 write into tenant 1.
        await Exec(
            """
            INSERT INTO pending_changes("table", op, intended_payload, requester, tenant, requester_context, "state")
            VALUES ('main.orders', 'insert', '{"name":"forged","tenant_id":1}', 'alice', '2',
                    '{"user_id":"alice","roles":["requester"],"tenant_id":1}', 'pending')
            """);

        var result = await ExecuteGraphQlAsync(
            "mutation { approve(pendingChangeId: \"1\") }", ApproverContext("bob", "manager", tenantId: 2));

        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("not found");
        (await CountAsync("orders", "name = 'forged'")).Should().Be(0);
        (await CountAsync("pending_changes", "id = 1 AND \"state\" = 'pending'")).Should().Be(1);
    }

    [Fact]
    public async Task StoreReads_ListOnlyTheCallersTenantsChanges()
    {
        // Before the fix any caller listed every tenant's queued payloads and requester
        // identities through the published store table.
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "tenant-one-change", RequesterContext());
        await ExecuteGraphQlAsync("mutation { blogs(insert: { name: \"tenantless-change\" }) }");

        async Task<string[]> ListAsync(IDictionary<string, object?> caller)
        {
            var result = await ExecuteGraphQlAsync(
                "{ pending_changes { data { intended_payload } } }", caller, readFilters: true);
            result.Errors.Should().BeNullOrEmpty();
            var json = new GraphQL.SystemTextJson.GraphQLSerializer().Serialize(result);
            return new[] { "tenant-one-change", "tenantless-change" }.Where(json.Contains).ToArray();
        }

        (await ListAsync(ApproverContext("bob", "manager", tenantId: 1))).Should().Equal("tenant-one-change");
        (await ListAsync(ApproverContext("bob", "manager", tenantId: 2))).Should().BeEmpty(
            "another tenant's queued change, payload and requester are invisible");
        (await ListAsync(new Dictionary<string, object?> { ["user_id"] = "carol", ["roles"] = new[] { "manager" } })).Should().Equal(
            new[] { "tenantless-change" }, "a caller with no tenant sees only changes queued without one");
    }

    [Fact]
    public async Task StoreReads_ShowQueuedPayloadsOnlyToTheRequesterAndTheTablesApprovers()
    {
        // Same tenant throughout: the payload bypasses the target table's policy, so a tenant
        // member who neither queued the change nor could review it must not read it.
        var executor = BuildExecutor();
        await EnqueueAsync(executor, "queued-by-alice", RequesterContext());

        async Task<bool> SeesAsync(IDictionary<string, object?> caller)
        {
            var result = await ExecuteGraphQlAsync(
                "{ pending_changes { data { intended_payload } } }", caller, readFilters: true);
            result.Errors.Should().BeNullOrEmpty();
            return new GraphQL.SystemTextJson.GraphQLSerializer().Serialize(result).Contains("queued-by-alice");
        }

        (await SeesAsync(ApproverContext("mallory", "member"))).Should().BeFalse(
            "a same-tenant caller without the approver role reads nothing from the queue");
        (await SeesAsync(new Dictionary<string, object?> { ["tenant_id"] = 1 })).Should().BeFalse(
            "an anonymous same-tenant caller reads nothing from the queue");
        (await SeesAsync(RequesterContext())).Should().BeTrue("the requester sees their own change");
        (await SeesAsync(ApproverContext("bob", "manager"))).Should().BeTrue("an approver of the table sees it");
    }

    // ---- fail-closed: a gated write with no store table is refused, not applied ----

    [Fact]
    public async Task MissingStoreTable_FailsClosed_AndAppliesNoWrite()
    {
        await Exec("DROP TABLE pending_changes");
        // Rebuild the model without the store table so the gate cannot resolve it.
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, async () =>
        {
            var factory = new SqliteDbConnFactory(ConnString);
            var model = await new DbModelLoader(factory, new MetadataLoader(Rules)).LoadAsync();
            return new Inputs(new Dictionary<string, object?> { ["model"] = model, ["connFactory"] = factory });
        });
        var executor = new MutationIntentExecutor(pathCache, BuiltInTransformers(), BuildHookProvider());

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "no-store", ["tenant_id"] = 1 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*not present in the model*");
        (await CountAsync("orders", "1 = 1")).Should().Be(1, "a gated write with no store must NOT reach the target table");
    }

    private static IDictionary<string, object?> RequesterContext()
        => new Dictionary<string, object?> { ["tenant_id"] = 1, ["user_id"] = "alice", ["roles"] = new[] { "requester" } };

    /// <summary>
    /// The user context an AUTHENTICATED GraphQL caller actually carries: the projected
    /// identity keys PLUS the raw <see cref="ClaimsPrincipal"/> under <c>"user"</c> and the
    /// per-claim-type arrays, exactly as <c>BifrostContext</c> builds it. A dictionary-only
    /// fixture cannot manifest the principal-serialization defect (a
    /// <see cref="Claim.Subject"/> back-reference is an object cycle), so every requester
    /// context assertion needs this variant to be non-vacuous.
    /// </summary>
    private static IDictionary<string, object?> PrincipalRequesterContext(
        string userId = "alice", string role = "requester", int tenantId = 1)
    {
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(ClaimTypes.Email, $"{userId}@example.com"),
            new Claim("tenant_id", tenantId.ToString()),
            new Claim(ClaimTypes.Role, role),
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        var context = new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId,
            ["user_id"] = userId,
            ["roles"] = new[] { role },
            ["user"] = principal,
        };
        foreach (var group in principal.Claims.GroupBy(claim => claim.Type))
            if (!context.ContainsKey(group.Key))
                context[group.Key] = group.Select(claim => claim.Value).ToArray();
        return context;
    }

    // Approvers decide from inside the requester's tenant (1) unless a fact says otherwise:
    // a change is only decidable by a caller in its own tenant.
    private static IDictionary<string, object?> ApproverContext(string userId, string role, int tenantId = 1)
        => new Dictionary<string, object?> { ["tenant_id"] = tenantId, ["user_id"] = userId, ["roles"] = new[] { role } };

    private static EnvelopeKeyManager NewKeyManager()
    {
        var rootKey = Enumerable.Range(1, FieldCipher.KeySize).Select(value => (byte)value).ToArray();
        return new EnvelopeKeyManager(new ConfigRootKeyProvider(rootKey), new InMemoryDataEncryptionKeyStore());
    }

    private async Task EnqueueAsync(MutationIntentExecutor executor, string name, IDictionary<string, object?> requester, string? secret = null)
    {
        var data = new Dictionary<string, object?> { ["name"] = name, ["tenant_id"] = 1 };
        if (secret is not null) data["secret"] = secret;
        Func<Task> enqueue = async () => await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Insert, Data = data,
            UserContext = requester, Endpoint = EndpointPath,
        });
        await enqueue.Should().ThrowAsync<BifrostExecutionError>();
    }

    private async Task<(string? Secret, string? BlindIndex)> ReadSecretAsync(string name)
    {
        await using var command = new SqliteCommand("SELECT secret, secret_bidx FROM orders WHERE name = $name", _keepAlive);
        command.Parameters.AddWithValue("$name", name);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    // The GraphQL harness for the TreeSync path: registers the approval intercept hook and the
    // before-commit composite in RequestServices, exactly as the host DI composes them, so the
    // nested sync runs the before-commit phase.
    private async Task<ExecutionResult> ExecuteGraphQlAsync(
        string mutation, IDictionary<string, object?>? userContext = null, bool readFilters = false,
        IMutationIntentExecutor? mutations = null, IDbModel? model = null)
    {
        model ??= _model;
        var schema = DbSchema.FromModel(model);
        var factory = new SqliteDbConnFactory(ConnString);

        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = Array.Empty<IMutationTransformer>(),
        });
        services.AddSingleton<IMutationIntentExecutor>(mutations ?? BuildExecutor());
        services.AddSingleton(KeyManager);
        services.AddSingleton<IBeforeCommitMutationHook, ApprovalInterceptMutationHook>();
        services.AddSingleton(sp => new BeforeCommitMutationHooks(
            sp.GetServices<IBeforeCommitMutationHook>().ToArray()));
        await using var provider = services.BuildServiceProvider();

        var executor = new DocumentExecuter();
        return await executor.ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.UserContext = userContext ?? new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = model,
                ["endpoint"] = EndpointPath,
                // readFilters: the production read funnel with no host transformers registered,
                // so only what the funnel itself enforces applies.
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, readFilters
                    ? new QueryTransformerService(new FilterTransformersWrap())
                    : BifrostQL.Core.Modules.NullQueryTransformerService.Instance),
            });
        });
    }
}
