using System.Reflection;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// Verifies the protocol-adapter mutation-intent entry point
/// (<see cref="IMutationIntentExecutor"/>): a programmatic insert/update/delete —
/// no GraphQL text — must pass through the same mutation transformer chain as a
/// GraphQL mutation. Tenant isolation pins inserts and scopes updates/deletes
/// (cross-tenant writes are no-ops, matching the GraphQL path), audit columns are
/// stamped server-side, and the optimistic-concurrency token bumps on success and
/// CONFLICTs when stale.
/// </summary>
public sealed class MutationIntentExecutorTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_mutation_intent_test;Mode=Memory;Cache=Shared";
    private const string EndpointPath = "/graphql";
    private SqliteConnection _keepAlive = null!;

    private static readonly string[] Rules =
    {
        "*.orders { tenant-filter: tenant_id; concurrency-token: row_version }",
        "*.orders.created_at { populate: created-on }",
        "*.orders.updated_at { populate: updated-on }",
        "*.notes { tenant-filter: tenant_id }",
        "*.events { tenant-filter: tenant_id; soft-delete: deleted_at; soft-delete-hard-role: purge_admin }",
        // policy-actions omits insert, so PolicyMutationTransformer denies an insert
        // through the Errors[] path (not a throw) — exercising the batch pipeline's
        // ErrorCode propagation.
        "*.locked { policy-actions: read,update }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("DROP TABLE IF EXISTS orders");
        await Exec("DROP TABLE IF EXISTS notes");
        await Exec(
            """
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                name TEXT NOT NULL,
                row_version INTEGER NOT NULL,
                created_at TEXT NULL,
                updated_at TEXT NULL
            )
            """);
        await Exec(
            """
            INSERT INTO orders(id, tenant_id, name, row_version, created_at, updated_at) VALUES
                (10, 1, 'tenant-one-order', 5, NULL, NULL),
                (20, 2, 'tenant-two-order', 3, NULL, NULL)
            """);
        await Exec(
            """
            CREATE TABLE notes (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                body TEXT NOT NULL
            )
            """);
        await Exec(
            """
            INSERT INTO notes(id, tenant_id, body) VALUES
                (1, 1, 'tenant-one-note'),
                (2, 2, 'tenant-two-note')
            """);

        await Exec("DROP TABLE IF EXISTS events");
        await Exec(
            """
            CREATE TABLE events (
                id INTEGER PRIMARY KEY,
                tenant_id INTEGER NOT NULL,
                label TEXT NOT NULL,
                deleted_at TEXT NULL
            )
            """);
        await Exec(
            """
            INSERT INTO events(id, tenant_id, label, deleted_at) VALUES
                (1, 1, 'live-event', NULL),
                (2, 1, 'already-soft-deleted', '2000-01-01 00:00:00')
            """);

        await Exec("DROP TABLE IF EXISTS locked");
        await Exec(
            """
            CREATE TABLE locked (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL
            )
            """);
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

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    /// <summary>
    /// Builds the executor with the same built-in security/audit/concurrency
    /// transformers the server auto-prepends (see WithBuiltInMutationTransformers),
    /// wired to the endpoint's cached model exactly like the hosted registration.
    /// </summary>
    private static MutationIntentExecutor BuildExecutor()
    {
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, async () =>
        {
            var factory = new SqliteDbConnFactory(ConnString);
            var model = await new DbModelLoader(factory, new MetadataLoader(Rules)).LoadAsync();
            return new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model,
                ["connFactory"] = factory,
            });
        });

        var transformers = new MutationTransformersWrap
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
            },
        };

        return new MutationIntentExecutor(pathCache, transformers);
    }

    private static IDictionary<string, object?> TenantContext(int tenantId) =>
        new Dictionary<string, object?> { ["tenant_id"] = tenantId };

    // ---- insert ---------------------------------------------------------

    [Fact]
    public async Task Insert_PinsTenantFromContext_OverridingClientValue_AndStampsAudit()
    {
        var executor = BuildExecutor();

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            // The caller tries to plant the row in tenant 2; the tenant
            // transformer must pin it to the caller's tenant 1.
            Data = new Dictionary<string, object?>
            {
                ["name"] = "intent-insert",
                ["tenant_id"] = 2,
                ["row_version"] = 1,
            },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        result.Value.Should().NotBeNull("the insert returns the generated identity");
        var id = Convert.ToInt64(result.Value);

        (await ScalarAsync($"SELECT tenant_id FROM orders WHERE id = {id}")).Should().Be("1");
        (await ScalarAsync($"SELECT name FROM orders WHERE id = {id}")).Should().Be("intent-insert");
        // Audit transformer proof: server-side stamps, never client-supplied.
        (await ScalarAsync($"SELECT created_at FROM orders WHERE id = {id}")).Should().NotBeNullOrEmpty();
        (await ScalarAsync($"SELECT updated_at FROM orders WHERE id = {id}")).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Insert_WithoutTenantContext_FailsClosed()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "x", ["row_version"] = 1 },
            UserContext = new Dictionary<string, object?>(),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*Tenant context required*");
        (await ScalarAsync("SELECT COUNT(*) FROM orders")).Should().Be("2", "nothing was written");
    }

    [Fact]
    public async Task Insert_WithPositionalPrimaryKey_FailsFast()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["body"] = "x" },
            PrimaryKey = new object?[] { 99 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*PrimaryKey is not valid for an insert*");
    }

    // ---- deferred restore ------------------------------------------------

    [Fact]
    public async Task Restore_HardDeletedRow_ReinsertsCapturedImageThroughTenantPipeline()
    {
        var executor = BuildExecutor();
        await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["row_version"] = 5 },
            PrimaryKey = new object?[] { 10 }, UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Restore, Restore = MutationRestoreCapability.HardDeleted,
            Data = new Dictionary<string, object?> { ["id"] = 10L, ["tenant_id"] = 1L, ["name"] = "tenant-one-order", ["row_version"] = 5L },
            UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        result.AffectedRows.Should().Be(1);
        (await ScalarAsync("SELECT name FROM orders WHERE id = 10 AND tenant_id = 1")).Should().Be("tenant-one-order");
    }

    [Fact]
    public async Task Restore_SoftDeletedRow_UsesCapturedTokenAndBypassesOnlySoftDeleteFilter()
    {
        var executor = BuildExecutor();

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            // Positive control: minted the way the deferred undo engine mints it.
            Table = "events", Action = MutationIntentAction.Restore,
            Restore = MutationRestoreCapability.SoftDeleted,
            Data = new Dictionary<string, object?> { ["label"] = "already-soft-deleted", ["deleted_at"] = null },
            PrimaryKey = new object?[] { 2 }, UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        result.AffectedRows.Should().Be(1);
        (await ScalarAsync("SELECT deleted_at FROM events WHERE id = 2")).Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Restore_HardDeletedRow_ForAnotherTenantFailsClosed()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Restore, Restore = MutationRestoreCapability.HardDeleted,
            Data = new Dictionary<string, object?> { ["id"] = 20L, ["tenant_id"] = 2L, ["name"] = "tenant-two-order", ["row_version"] = 3L },
            UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        // Parity: the deferred-restore tenant-scope denial is an access-control condition, so it must
        // carry AccessDeniedCode — the SAME signal the read-side TenantFilterTransformer throws — so every
        // transport funnel maps it to the denied class (gRPC UNIMPLEMENTED, chat 403), never a generic
        // INTERNAL/500. Non-vacuous: with the tag stripped from TenantMutationTransformer the code is null.
        (await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*outside the caller's tenant scope*"))
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT tenant_id FROM orders WHERE id = 20")).Should().Be("2");
    }

    // ---- restore is an unforgeable capability (M2) -----------------------

    /// <summary>
    /// An external <see cref="IMutationIntentExecutor"/> caller (MCP write tool,
    /// protocol adapter, host code) must not be able to re-create a hard-deleted
    /// row by asking for the Restore action. Only the deferred undo engine — which
    /// holds the internal restore capability — may mint a restore intent.
    /// </summary>
    [Fact]
    public async Task Restore_ExternalIntentWithoutCapability_CannotReinsertHardDeletedRow()
    {
        var executor = BuildExecutor();
        await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?> { ["row_version"] = 5 },
            PrimaryKey = new object?[] { 10 }, UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders", Action = MutationIntentAction.Restore,
            Data = new Dictionary<string, object?> { ["id"] = 10L, ["tenant_id"] = 1L, ["name"] = "tenant-one-order", ["row_version"] = 5L },
            UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*restore capability*");
        (await ScalarAsync("SELECT COUNT(*) FROM orders WHERE id = 10")).Should().Be("0", "the deleted row stays deleted");
    }

    /// <summary>
    /// The soft-delete half: a forged restore intent must not lift the
    /// <c>deleted_at IS NULL</c> guard that <see cref="MutationTransformerBase"/>
    /// drops only for the deferred undo path.
    /// </summary>
    [Fact]
    public async Task Restore_ExternalIntentWithoutCapability_LeavesSoftDeletedRowDeleted()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "events", Action = MutationIntentAction.Restore,
            Data = new Dictionary<string, object?> { ["label"] = "already-soft-deleted", ["deleted_at"] = null },
            PrimaryKey = new object?[] { 2 }, UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        // Message-scoped on purpose: before the fix this path threw a DIFFERENT error
        // ("PrimaryKey is not valid for an insert"), so an untyped throw assertion here
        // would have been vacuous.
        await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*restore capability*");
        (await ScalarAsync("SELECT deleted_at FROM events WHERE id = 2")).Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// An update of nothing but the soft-delete column has nothing to set: only a delete or a
    /// restore writes that column.
    /// </summary>
    [Fact]
    public async Task Update_ExternalIntent_CannotClearSoftDeleteOnDeletedRow()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "events", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["deleted_at"] = null },
            PrimaryKey = new object?[] { 2 }, UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(MutationArgumentBinder.NoUpdateColumnsCode);
        (await ScalarAsync("SELECT deleted_at FROM events WHERE id = 2")).Should().NotBeNullOrEmpty();
    }

    /// <summary>A whole row sent back with a NULL deletion time does not reach a deleted row either.</summary>
    [Fact]
    public async Task Update_WholeRowWithNullSoftDeleteColumn_LeavesADeletedRowDeleted()
    {
        var executor = BuildExecutor();

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "events", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["label"] = "back", ["deleted_at"] = null },
            PrimaryKey = new object?[] { 2 }, UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        result.AffectedRows.Should().Be(0);
        (await ScalarAsync("SELECT label FROM events WHERE id = 2")).Should().Be("already-soft-deleted");
        (await ScalarAsync("SELECT deleted_at FROM events WHERE id = 2")).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Update_LeavesTheSoftDeleteColumnOfALiveRowUnset()
    {
        var executor = BuildExecutor();

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "events", Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["label"] = "changed", ["deleted_at"] = "2020-01-01 00:00:00" },
            PrimaryKey = new object?[] { 1 }, UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        result.AffectedRows.Should().Be(1);
        (await ScalarAsync("SELECT label FROM events WHERE id = 1")).Should().Be("changed");
        (await ScalarAsync("SELECT deleted_at FROM events WHERE id = 1")).Should().BeNullOrEmpty();
    }

    /// <summary>A re-inserted row keeps the deletion time its captured image holds.</summary>
    [Fact]
    public async Task Restore_HardDeletedRow_KeepsTheCapturedSoftDeleteColumn()
    {
        await Exec("DELETE FROM events WHERE id = 2");
        var executor = BuildExecutor();

        await executor.ExecuteAsync(new MutationIntent
        {
            Table = "events", Action = MutationIntentAction.Restore, Restore = MutationRestoreCapability.HardDeleted,
            Data = new Dictionary<string, object?>
            {
                ["id"] = 2, ["tenant_id"] = 1, ["label"] = "already-soft-deleted", ["deleted_at"] = "2000-01-01 00:00:00",
            },
            UserContext = TenantContext(1), Endpoint = EndpointPath,
        });

        (await ScalarAsync("SELECT deleted_at FROM events WHERE id = 2")).Should().Be("2000-01-01 00:00:00");
    }

    /// <summary>
    /// Public-surface guard: no restore member of <see cref="MutationIntent"/> may
    /// be forgeable from outside the assembly. A bool/enum/string flag, or a marker
    /// type an external caller can construct or read off a public static member,
    /// makes the capability a suggestion rather than a capability.
    /// </summary>
    [Fact]
    public void MutationIntent_ExposesNoExternallyMintableRestoreMember()
    {
        var restoreMembers = typeof(MutationIntent)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.Name.Contains("Restore", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var member in restoreMembers)
        {
            var type = Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType;

            (type.IsPrimitive || type.IsEnum || type == typeof(string))
                .Should().BeFalse($"{member.Name} must not be a forgeable scalar flag");
            type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .Should().BeEmpty($"external code must not be able to construct {type.Name}");
            type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => type.IsAssignableFrom(f.FieldType))
                .Should().BeEmpty($"{type.Name} must expose no public static instance");
            type.GetProperties(BindingFlags.Public | BindingFlags.Static)
                .Where(p => type.IsAssignableFrom(p.PropertyType))
                .Should().BeEmpty($"{type.Name} must expose no public static instance");
            type.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => type.IsAssignableFrom(m.ReturnType))
                .Should().BeEmpty($"{type.Name} must expose no public factory");
        }
    }

    // ---- update: concurrency + audit ------------------------------------

    [Fact]
    public async Task Update_WithCurrentToken_Writes_BumpsVersion_AndStampsUpdatedAt()
    {
        var executor = BuildExecutor();

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "updated-via-intent", ["row_version"] = 5 },
            PrimaryKey = new object?[] { 10 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        // Single-key table: the GraphQL update field returns the key value.
        Convert.ToInt64(result.Value).Should().Be(10L);
        (await ScalarAsync("SELECT name FROM orders WHERE id = 10")).Should().Be("updated-via-intent");
        (await ScalarAsync("SELECT row_version FROM orders WHERE id = 10")).Should().Be("6", "the concurrency token bumps on every write");
        (await ScalarAsync("SELECT updated_at FROM orders WHERE id = 10")).Should().NotBeNullOrEmpty();
        (await ScalarAsync("SELECT created_at FROM orders WHERE id = 10")).Should().BeNullOrEmpty("created-on stamps on INSERT only");
    }

    [Fact]
    public async Task Update_WithStaleToken_ConflictsAndLeavesRowUntouched()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "stomp", ["row_version"] = 4 },
            PrimaryKey = new object?[] { 10 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*concurrency token no longer matches*"))
            .Which.ErrorCode.Should().Be("CONFLICT");
        (await ScalarAsync("SELECT name FROM orders WHERE id = 10")).Should().Be("tenant-one-order");
        (await ScalarAsync("SELECT row_version FROM orders WHERE id = 10")).Should().Be("5");
    }

    [Fact]
    public async Task Update_WithoutToken_IsRejected()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "orders",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["name"] = "no-token" },
            PrimaryKey = new object?[] { 10 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*must include the concurrency token*");
    }

    [Fact]
    public async Task Update_WithOnlyThePrimaryKey_IsRefusedWithAConstantMessage()
    {
        // The wire seam has no schema validation, so a key-only update arrives here
        // directly; it is refused rather than reported as a zero-row success.
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 1 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        var error = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        error.Message.Should().Be("An update must set at least one non-key column.");
        error.ErrorCode.Should().Be("NO_UPDATE_COLUMNS");
        (await ScalarAsync("SELECT body FROM notes WHERE id = 1")).Should().Be("tenant-one-note");
    }

    // ---- update/delete: tenant isolation ---------------------------------

    [Fact]
    public async Task Update_CrossTenant_IsNoOp_RowUntouched()
    {
        var executor = BuildExecutor();

        // Tenant 2 addresses tenant 1's note. The tenant transformer ANDs
        // tenant_id = 2 onto the WHERE, so no row matches — a silent no-op,
        // exactly like the GraphQL path (no token on notes, so no CONFLICT).
        await executor.ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = MutationIntentAction.Update,
            Data = new Dictionary<string, object?> { ["body"] = "hijacked" },
            PrimaryKey = new object?[] { 1 },
            UserContext = TenantContext(2),
            Endpoint = EndpointPath,
        });

        (await ScalarAsync("SELECT body FROM notes WHERE id = 1")).Should().Be("tenant-one-note");
    }

    [Fact]
    public async Task Delete_CrossTenant_IsNoOp_RowRemains()
    {
        var executor = BuildExecutor();

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 1 },
            UserContext = TenantContext(2),
            Endpoint = EndpointPath,
        });

        result.Value.Should().Be(0, "the tenant scope matched no rows");
        result.AffectedRows.Should().Be(0, "intent callers must not infer a write count from Value");
        (await ScalarAsync("SELECT COUNT(*) FROM notes WHERE id = 1")).Should().Be("1");
    }

    [Fact]
    public async Task Delete_OwnTenantRow_Deletes()
    {
        var executor = BuildExecutor();

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 1 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        result.Value.Should().Be(1);
        result.AffectedRows.Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM notes WHERE id = 1")).Should().Be("0");
    }

    // ---- delete: pipeline decides soft-vs-hard; declared hard-delete route ----

    [Fact]
    public async Task Delete_OnSoftDeleteTable_PipelineSoftDeletes_RowRemainsStamped()
    {
        var executor = BuildExecutor();

        // A plain Delete intent carries NO hard_delete argument. On a soft-delete
        // table the pipeline rewrites it to an UPDATE (deleted_at stamped) — the
        // caller never special-cases soft-delete.
        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "events",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 1 },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        result.Value.Should().Be(1, "one row was soft-deleted");
        (await ScalarAsync("SELECT COUNT(*) FROM events WHERE id = 1")).Should().Be("1", "the row is still present (soft delete)");
        (await ScalarAsync("SELECT deleted_at FROM events WHERE id = 1")).Should().NotBeNullOrEmpty("soft-delete stamped deleted_at");
    }

    [Fact]
    public async Task Delete_WithHardDeleteModuleArgument_AndRole_HardPurgesTheRow()
    {
        var executor = BuildExecutor();

        // The declared hard-delete route: the hard_delete module argument (role-gated
        // by soft-delete-hard-role) bypasses the soft-delete rewrite and runs a real
        // DELETE — reaching an already-soft-deleted row that a soft-delete UPDATE
        // (WHERE deleted_at IS NULL) could never touch.
        var context = TenantContext(1);
        context["roles"] = new[] { "purge_admin" };

        var result = await executor.ExecuteAsync(new MutationIntent
        {
            Table = "events",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 2 },
            UserContext = context,
            ModuleArguments = new Dictionary<string, object?>
            {
                [BifrostQL.Core.Modules.SoftDeleteModuleApi.HardDeleteKey] = true,
            },
            Endpoint = EndpointPath,
        });

        result.Value.Should().Be(1, "the hard delete removed one row");
        (await ScalarAsync("SELECT COUNT(*) FROM events WHERE id = 2")).Should().Be("0", "the row was physically deleted");
    }

    [Fact]
    public async Task Delete_WithHardDeleteModuleArgument_WithoutRole_IsDenied()
    {
        var executor = BuildExecutor();

        // hard_delete without the table's required soft-delete-hard-role must be
        // denied — the role gate runs on the intent path exactly as on GraphQL.
        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "events",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 2 },
            UserContext = TenantContext(1),
            ModuleArguments = new Dictionary<string, object?>
            {
                [BifrostQL.Core.Modules.SoftDeleteModuleApi.HardDeleteKey] = true,
            },
            Endpoint = EndpointPath,
        });

        // Parity: the hard-delete role gate is an access-control denial, so it must carry AccessDeniedCode
        // — the SAME signal the read/policy guards throw — so every transport funnel maps it to the denied
        // class, never a generic INTERNAL/500. Non-vacuous: with the tag stripped from
        // SoftDeleteMutationTransformerBase the pipeline throw is codeless and this assertion fails.
        (await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*requires role 'purge_admin'*"))
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT COUNT(*) FROM events WHERE id = 2")).Should().Be("1", "denied hard delete left the row");
    }

    [Fact]
    public async Task BatchDelete_WithHardDeleteModuleArgument_AndRole_HardPurgesTheRow()
    {
        // The batch intent carries module arguments as the single-row intent does. Row 2 is
        // already soft-deleted, so only a real DELETE (the hard_delete route) can reach it: a
        // soft-delete UPDATE scoped to deleted_at IS NULL affects nothing.
        // RED with ModuleArguments not passed to the batch pipeline: 0 rows, row 2 survives.
        var executor = BuildExecutor();
        var context = TenantContext(1);
        context["roles"] = new[] { "purge_admin" };

        var result = await executor.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "events",
            Actions = new[]
            {
                new MutationBatchAction(MutationIntentAction.Delete, new Dictionary<string, object?> { ["id"] = 2 }),
            },
            UserContext = context,
            ModuleArguments = new Dictionary<string, object?>
            {
                [BifrostQL.Core.Modules.SoftDeleteModuleApi.HardDeleteKey] = true,
            },
            Endpoint = EndpointPath,
        });

        result.TotalAffected.Should().Be(1);
        (await ScalarAsync("SELECT COUNT(*) FROM events WHERE id = 2")).Should().Be("0", "the row was physically deleted");
    }

    [Fact]
    public async Task BatchDelete_WithHardDeleteModuleArgument_WithoutRole_IsDenied()
    {
        // The role gate applies to the batch route too: module arguments are not a bypass.
        var executor = BuildExecutor();

        var act = () => executor.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "events",
            Actions = new[]
            {
                new MutationBatchAction(MutationIntentAction.Delete, new Dictionary<string, object?> { ["id"] = 2 }),
            },
            UserContext = TenantContext(1),
            ModuleArguments = new Dictionary<string, object?>
            {
                [BifrostQL.Core.Modules.SoftDeleteModuleApi.HardDeleteKey] = true,
            },
            Endpoint = EndpointPath,
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*requires role 'purge_admin'*"))
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT COUNT(*) FROM events WHERE id = 2")).Should().Be("1", "denied hard delete left the row");
    }

    // ---- fail fast --------------------------------------------------------

    [Fact]
    public async Task UnknownTable_FailsFast()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "no_such_table",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["name"] = "x" },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        await act.Should().ThrowAsync<Exception>();
    }

    // ---- batch condition tagging ----------------------------------------

    [Fact]
    public async Task Batch_TenantDenied_CarriesAccessDeniedCode()
    {
        // Parity with the single-row path and rule 10: a tenant-scope denial inside a
        // BATCH action must carry AccessDeniedCode — the SAME signal the single-row
        // pipeline throws — so every transport funnel maps it to the denied class
        // (gRPC UNIMPLEMENTED, chat 403), never a generic INTERNAL/500. The batch
        // pipeline previously dropped the transformer's ErrorCode on abort.
        // Non-vacuous: without the ErrorCode propagation the code is null.
        var executor = BuildExecutor();

        var act = () => executor.ExecuteBatchAsync(new MutationBatchIntent
        {
            Table = "locked",
            Actions = new[]
            {
                new MutationBatchAction(MutationIntentAction.Insert,
                    new Dictionary<string, object?> { ["name"] = "x" }),
            },
            UserContext = TenantContext(1),
            Endpoint = EndpointPath,
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*Access denied by authorization policy*"))
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await ScalarAsync("SELECT COUNT(*) FROM locked")).Should().Be("0", "the denied batch wrote nothing");
    }

    [Fact]
    public async Task UnknownEndpoint_FailsFast()
    {
        var executor = BuildExecutor();

        var act = () => executor.ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = MutationIntentAction.Delete,
            Data = new Dictionary<string, object?>(),
            PrimaryKey = new object?[] { 1 },
            UserContext = TenantContext(1),
            Endpoint = "/nope",
        });

        await act.Should().ThrowAsync<BifrostExecutionError>()
            .WithMessage("*Unknown BifrostQL endpoint*");
    }
}
