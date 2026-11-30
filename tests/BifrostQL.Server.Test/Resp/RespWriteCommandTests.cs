using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// Handler-level tests for the RESP slice-5 WRITE surface (SET/HSET/DEL). They prove, against a
    /// tenant-aware fake mutation executor that models the pipeline's WHERE narrowing, that:
    /// writes are OFF BY DEFAULT (disabled → clean -ERR and NO intent executed); enabling them routes
    /// SET/HSET/DEL through <see cref="IMutationIntentExecutor"/> under the session identity with the
    /// right table/op/columns/PK; an identity cannot mutate another tenant's row (zero rows affected,
    /// row unchanged); identity is fail-closed before AUTH over the wire; and unknown table/column and
    /// malformed JSON are clean -ERRs that execute nothing. Composite PKs flow positionally, never [0].
    /// </summary>
    public sealed class RespWriteCommandTests
    {
        // ---- OFF BY DEFAULT (the non-negotiable gate) -----------------------

        [Fact]
        public async Task Set_WritesDisabled_IsCleanError_AndNeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: false);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"name\":\"changed\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WritesDisabledError);
            executor.Intents.Should().BeEmpty("a disabled write surface must build no mutation intent");
            executor.Row("users", 1)!["name"].Should().Be("alice", "nothing was written");
        }

        [Fact]
        public async Task HSet_WritesDisabled_IsCleanError_AndNeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: false);
            var reply = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "users:1", "name", "changed"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WritesDisabledError);
            executor.Intents.Should().BeEmpty();
        }

        [Fact]
        public async Task Del_WritesDisabled_IsCleanError_AndNeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: false);
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WritesDisabledError);
            executor.Intents.Should().BeEmpty();
            executor.Row("users", 1).Should().NotBeNull("the row must still exist");
        }

        // ---- SET (update through the pipeline) ------------------------------

        [Fact]
        public async Task Set_EnabledWrites_UpdatesRow_ThroughMutationIntent_UnderIdentity()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"name\":\"alice2\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespSimpleString>().Which.Value.Should().Be(RespProtocol.Ok);

            executor.Intents.Should().HaveCount(1);
            var intent = executor.Intents[0];
            intent.Table.Should().Be("dbo.users");
            intent.Action.Should().Be(MutationIntentAction.Update);
            intent.Data.Should().Contain(new KeyValuePair<string, object?>("name", "alice2"));
            intent.Data.Should().NotContainKey("id", "the PK comes from the key, never the SET data");
            intent.PrimaryKey.Should().Equal(new object?[] { 1L }, "the PK is carried positionally from the key");
            // The audit ACTOR resolves from the identity: the mutation runs under the session context.
            intent.UserContext.Should().Contain(new KeyValuePair<string, object?>("tenantId", 1));

            executor.Row("users", 1)!["name"].Should().Be("alice2", "the pipeline applied the update");
        }

        [Fact]
        public async Task Set_MissingRow_IsZeroAffected_RepliesNil_NotOk()
        {
            // SET is an UPDATE, not an insert: an absent PK is narrowed to zero rows and nothing is
            // created. A zero-affected write must NOT reply +OK (that would report a phantom success);
            // it replies RESP nil, indistinguishable from a row hidden by tenant/policy scope.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:999", "{\"name\":\"ghost\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespBulkString>().Which.Value.Should().BeNull("a zero-affected SET replies nil, not +OK");
            executor.Row("users", 999).Should().BeNull("SET must not insert a missing row");
        }

        // A zero-row SET answered the RESP2 null bulk ($-1) even after HELLO 3.
        [Fact]
        public async Task Set_Resp3Session_ZeroAffected_RepliesResp3Null_MissingAndHiddenAlike()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            session.Protocol = RespProtocol.Resp3;

            var missing = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:999", "{\"name\":\"ghost\"}"), CancellationToken.None);
            var hidden = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:3", "{\"name\":\"hacked\"}"), CancellationToken.None);
            var wrote = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"name\":\"alice2\"}"), CancellationToken.None);

            missing.Should().BeOfType<RespNull>("a RESP3 session gets the RESP3 Null for a zero-row write");
            hidden.Should().Be(missing, "a scoped-away write must answer exactly like a missing row");
            wrote.Should().BeOfType<RespSimpleString>().Which.Value.Should().Be(RespProtocol.Ok);
            executor.Row("users", 3)!["name"].Should().Be("carol");
        }

        [Fact]
        public async Task Set_OnAnotherTenantsRow_IsZeroAffected_RepliesNil_IndistinguishableFromMissing()
        {
            // Tenant 1 targets users:3 (tenant 2). The pipeline narrows it to zero rows: the reply is the
            // SAME nil a missing row gets, so a hidden row's existence never leaks over the wire.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:3", "{\"name\":\"hacked\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespBulkString>().Which.Value.Should().BeNull(
                "a scoped-away SET must reply nil, never +OK — the update Value is the KEY, not a count");
            executor.Row("users", 3)!["name"].Should().Be("carol", "an out-of-scope row must be untouched");
        }

        [Fact]
        public async Task Set_PkValueZero_RealWrite_RepliesOk()
        {
            // The PK value 0 case: a genuine write to users:0 affects one row and must reply +OK. Reading
            // the intent's Value (== 0, the key) as a count would misfire and report a phantom no-op.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:0", "{\"name\":\"zero2\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespSimpleString>().Which.Value.Should().Be(RespProtocol.Ok);
            executor.Row("users", 0)!["name"].Should().Be("zero2");
        }

        [Fact]
        public async Task Set_NullAffectedRows_DoesNotReplyOk()
        {
            // A result whose AffectedRows is null must NEVER read as success (fail-open guard, invariant 8b):
            // even with a nonzero Value present, the write reports nil, not +OK.
            var services = ServicesWithFixedResult(new MutationIntentResult { Value = 1L, AffectedRows = null });
            var session = AuthedSession(Tenant1);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"name\":\"x\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespBulkString>().Which.Value.Should().BeNull(
                "a null AffectedRows must not be treated as a successful write");
        }

        [Fact]
        public async Task Set_CompositePk_UpdatesInSchemaOrder()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "order_items:10:2", "{\"sku\":\"gizmo\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespSimpleString>().Which.Value.Should().Be(RespProtocol.Ok);
            executor.Intents[0].PrimaryKey.Should().Equal(new object?[] { 10L, 2L });
            executor.CompositeRow("order_items", 10, 2)!["sku"].Should().Be("gizmo");
        }

        [Fact]
        public async Task Set_BodyPrimaryKeyMatchingKey_IsAllowed_AndNotWritten()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"id\":1,\"name\":\"alice3\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespSimpleString>().Which.Value.Should().Be(RespProtocol.Ok);
            executor.Intents[0].Data.Should().NotContainKey("id", "a matching body PK is dropped, not set");
            executor.Intents[0].Data.Should().ContainKey("name");
        }

        [Fact]
        public async Task Set_BodyPrimaryKeyConflictingWithKey_IsCleanError_NeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"id\":2,\"name\":\"x\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().StartWith("ERR ");
            executor.Intents.Should().BeEmpty("a SET must never move a row's identity");
        }

        [Fact]
        public async Task Set_NoWritableColumns_IsCleanError_NeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{}"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().StartWith("ERR ");
            executor.Intents.Should().BeEmpty();
        }

        [Fact]
        public async Task Set_MalformedJson_IsCleanError_NeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "not-json"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().StartWith("ERR ");
            executor.Intents.Should().BeEmpty("a malformed body must never execute");
        }

        [Fact]
        public async Task Set_UnknownColumn_IsCleanError_NeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"nope\":\"x\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("unknown column 'nope'");
            executor.Intents.Should().BeEmpty();
        }

        [Fact]
        public async Task Set_ValueWithSqlMetacharacters_IsBoundAsData_NotConcatenated()
        {
            // The value is carried as intent Data (a bound parameter downstream), never spliced into text.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:1", "{\"name\":\"'; DROP TABLE users;--\"}"), CancellationToken.None);

            executor.Intents[0].Data["name"].Should().Be("'; DROP TABLE users;--");
        }

        // ---- HSET (named-column update) -------------------------------------

        [Fact]
        public async Task HSet_SetsNamedColumns_ReturnsFieldCount()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "users:1", "name", "bob"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(1);
            var intent = executor.Intents.Should().ContainSingle().Which;
            intent.Action.Should().Be(MutationIntentAction.Update);
            intent.Data.Should().Contain(new KeyValuePair<string, object?>("name", "bob"));
            intent.PrimaryKey.Should().Equal(new object?[] { 1L });
            executor.Row("users", 1)!["name"].Should().Be("bob");
        }

        [Fact]
        public async Task HSet_PrimaryKeyColumn_IsRefused_NeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "users:1", "id", "9"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("primary-key column 'id'");
            executor.Intents.Should().BeEmpty();
        }

        [Fact]
        public async Task HSet_OddArgumentCount_IsCleanError()
        {
            var (_, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "users:1", "name"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WrongArgCount("HSET"));
        }

        // ---- DEL (delete through the pipeline) ------------------------------

        [Fact]
        public async Task Del_DeletesRow_ThroughDeleteIntent_ReturnsCount()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(1);
            // The adapter routes a DELETE and lets the pipeline decide hard vs soft — it never bypasses.
            executor.Intents.Should().ContainSingle().Which.Action.Should().Be(MutationIntentAction.Delete);
            executor.Row("users", 1).Should().BeNull();
        }

        [Fact]
        public async Task Del_MultipleKeys_CountsOnlyRowsActuallyDeleted()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            // users:1 exists, users:999 missing → only one row deleted.
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1", "users:999"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(1);
            // The RESP integer reply is the count of keys that ACTUALLY deleted a row, which must
            // survive the move to the batch API — TotalAffected, not the number of keys supplied.
            executor.BatchIntents.Should().ContainSingle();
        }

        [Fact]
        public async Task Del_MultipleKeys_RunsAsOneBatch_NotOneCommittedIntentPerKey()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1", "users:2"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(2);

            // A loop of single-row intents commits each key independently: N transactions and N
            // round-trips, with no way to roll the earlier keys back. One batch = one transaction.
            executor.Intents.Should().BeEmpty("a multi-key DEL must not issue per-key single intents");
            var batch = executor.BatchIntents.Should().ContainSingle().Which;
            batch.Table.Should().Be("dbo.users");
            batch.Actions.Should().HaveCount(2);
            batch.Actions.Should().OnlyContain(a => a.Action == MutationIntentAction.Delete);
            // Identity travels with the batch, so the pipeline narrows scope from the caller.
            batch.UserContext.Should().ContainKey("tenantId");
        }

        [Fact]
        public async Task Del_MultipleKeys_WhenOneKeyIsVetoed_DeletesNothing()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            // The SECOND key's write is vetoed (as a policy/tenant mutation transformer would).
            // Looping one committed intent per key, the FIRST key's delete has already committed by
            // then and cannot be undone — a partially applied DEL. As one batch it rolls back whole.
            executor.FailBatchActionAtIndex = 1;

            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1", "users:2"), CancellationToken.None);

            reply.Should().BeOfType<RespError>();
            executor.Row("users", 1).Should().NotBeNull("a vetoed batch must roll the earlier keys back");
            executor.Row("users", 2).Should().NotBeNull();
        }

        [Fact]
        public async Task Del_SingleKey_StillUsesASingleRowIntent()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1"), CancellationToken.None);

            // One key is already one transaction; wrapping it in a batch would buy nothing and
            // would subject it to the table's batch-size machinery for no reason.
            executor.Intents.Should().ContainSingle();
            executor.BatchIntents.Should().BeEmpty();
        }

        [Fact]
        public async Task Del_KeysAcrossTables_BatchesPerTable()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1", "order_items:10:2", "users:2"),
                CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(3);

            // MutationBatchIntent is per-table, so the maximum available atomicity is one batch per
            // distinct table. Keys are grouped, not interleaved into per-key intents.
            executor.Intents.Should().BeEmpty();
            executor.BatchIntents.Should().HaveCount(2);
            executor.BatchIntents.Select(b => b.Table).Should().BeEquivalentTo(new[] { "dbo.users", "dbo.order_items" });
            executor.BatchIntents.Single(b => b.Table == "dbo.users").Actions.Should().HaveCount(2);
        }

        [Fact]
        public async Task Del_OneBadKey_RejectsWholeCommand_NoPartialDelete()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:1", "ghosts:1"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("unknown table 'ghosts'");
            executor.Intents.Should().BeEmpty("a malformed key must not delete any row");
            executor.Row("users", 1).Should().NotBeNull();
        }

        [Fact]
        public async Task Del_CompositePk_DeletesInSchemaOrder()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "order_items:10:2"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(1);
            executor.Intents[0].PrimaryKey.Should().Equal(new object?[] { 10L, 2L });
            executor.CompositeRow("order_items", 10, 2).Should().BeNull();
        }

        // ---- TENANT SCOPING: A cannot mutate B's row ------------------------

        [Fact]
        public async Task Set_OnAnotherTenantsRow_AffectsZeroRows_RowUnchanged()
        {
            // Tenant 1 targets users:3, which belongs to tenant 2. The pipeline's tenant predicate
            // narrows it out, so the update touches nothing — A cannot write B's row.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "users:3", "{\"name\":\"hacked\"}"), CancellationToken.None);

            executor.Row("users", 3)!["name"].Should().Be("carol", "an out-of-scope row must be untouched");
        }

        [Fact]
        public async Task Del_OnAnotherTenantsRow_DeletesNothing_ReturnsZero()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "users:3"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(0, "an out-of-scope key deletes nothing");
            executor.Row("users", 3).Should().NotBeNull("B's row must survive A's DEL");
        }

        [Fact]
        public async Task HSet_OnAnotherTenantsRow_WritesNothing_RepliesZero()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "users:3", "name", "hacked"), CancellationToken.None);

            // A scoped-away HSET wrote no field: it reports 0, indistinguishable from a missing row —
            // never the supplied field count, which would report a phantom success.
            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(0);
            executor.Row("users", 3)!["name"].Should().Be("carol");
        }

        [Fact]
        public async Task HSet_MissingRow_IsZeroAffected_RepliesZero()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "users:999", "name", "ghost"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(0, "a zero-affected HSET reports 0, not the field count");
        }

        [Fact]
        public async Task HSet_NullAffectedRows_RepliesZero()
        {
            var services = ServicesWithFixedResult(new MutationIntentResult { Value = 1L, AffectedRows = null });
            var session = AuthedSession(Tenant1);
            var reply = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "users:1", "name", "x"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(0,
                "a null AffectedRows must not be treated as a successful write");
        }

        // ---- MSET (multi-key SET, one batch per table) ----------------------

        [Fact]
        public async Task MSet_WritesDisabled_IsCleanError_AndNeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: false);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"name\":\"x\"}", "users:2", "{\"name\":\"y\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WritesDisabledError);
            executor.Intents.Should().BeEmpty();
            executor.BatchIntents.Should().BeEmpty();
        }

        [Fact]
        public async Task MSet_MultiKey_OneBatchPerTable_ReturnsUpdatedCount()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"name\":\"alice2\"}", "users:2", "{\"name\":\"bob2\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(2);
            executor.Intents.Should().BeEmpty("multi-key MSET must not loop single-row intents");
            var batch = executor.BatchIntents.Should().ContainSingle().Which;
            batch.Table.Should().Be("dbo.users");
            batch.Actions.Should().HaveCount(2);
            batch.Actions.Should().OnlyContain(a => a.Action == MutationIntentAction.Update);
            // Each action carries the PK (schema-resolved, never [0]) plus the SET columns as data.
            batch.Actions[0].Data.Should().Contain(new KeyValuePair<string, object?>("name", "alice2"));
            batch.Actions[0].Data.Keys.Should().Contain("id");
            batch.UserContext.Should().Contain(new KeyValuePair<string, object?>("tenantId", 1));
            executor.Row("users", 1)!["name"].Should().Be("alice2");
            executor.Row("users", 2)!["name"].Should().Be("bob2");
        }

        [Fact]
        public async Task MSet_SinglePair_UsesSingleRowIntent()
        {
            // One pair is already one transaction: a batch would buy nothing (the DEL rule).
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"name\":\"solo\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(1);
            executor.BatchIntents.Should().BeEmpty();
            executor.Intents.Should().ContainSingle().Which.Action.Should().Be(MutationIntentAction.Update);
            executor.Row("users", 1)!["name"].Should().Be("solo");
        }

        [Fact]
        public async Task MSet_ScopedAwayKey_IsNotCounted_AndRowUntouched()
        {
            // Tenant 1 writes users:1 (in scope) and users:3 (tenant 2): the pipeline narrows the
            // second to zero rows, so the count is 1 and carol is untouched — indistinguishable
            // from a missing key, never a phantom count.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"name\":\"mine\"}", "users:3", "{\"name\":\"hacked\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(1);
            executor.Row("users", 1)!["name"].Should().Be("mine");
            executor.Row("users", 3)!["name"].Should().Be("carol", "an out-of-scope row must be untouched");
        }

        [Fact]
        public async Task MSet_OddArguments_IsCleanError()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"name\":\"x\"}", "users:2"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WrongArgCount("MSET"));
            executor.Intents.Should().BeEmpty();
            executor.BatchIntents.Should().BeEmpty();
        }

        [Fact]
        public async Task MSet_MalformedSecondPair_IsCleanError_NeverExecutes()
        {
            // Parse-then-execute: the FIRST pair is valid, but the whole command must reject
            // without writing it when the second pair fails validation.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"name\":\"x\"}", "users:2", "not-json"), CancellationToken.None);

            reply.Should().BeOfType<RespError>();
            executor.Intents.Should().BeEmpty();
            executor.BatchIntents.Should().BeEmpty();
            executor.Row("users", 1)!["name"].Should().Be("alice", "no pair may write when any pair is invalid");
        }

        [Fact]
        public async Task MSet_BodyPrimaryKeyConflict_IsCleanError_NeverExecutes()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"id\":2,\"name\":\"x\"}", "users:2", "{\"name\":\"y\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("primary-key");
            executor.BatchIntents.Should().BeEmpty();
        }

        [Fact]
        public async Task MSet_MixedTables_GroupsPerTable()
        {
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET",
                    "users:1", "{\"name\":\"a2\"}",
                    "users:2", "{\"name\":\"b2\"}",
                    "order_items:10:2", "{\"sku\":\"gadget\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespInteger>().Which.Value.Should().Be(3);
            executor.BatchIntents.Should().HaveCount(2);
            executor.BatchIntents.Select(b => b.Table).Should().BeEquivalentTo(new[] { "dbo.users", "dbo.order_items" });
            executor.CompositeRow("order_items", 10, 2)!["sku"].Should().Be("gadget");
        }

        [Fact]
        public async Task MSet_MidBatchVeto_RollsBackWholeTableBatch()
        {
            // A veto on the second action must leave the FIRST action's row unchanged: one batch,
            // one transaction — never a partially applied MSET.
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true);
            executor.FailBatchActionAtIndex = 1;
            var reply = await new RespMSetCommandHandler().HandleAsync(
                Ctx(services, session, "MSET", "users:1", "{\"name\":\"x\"}", "users:2", "{\"name\":\"y\"}"), CancellationToken.None);

            reply.Should().BeOfType<RespError>();
            executor.Row("users", 1)!["name"].Should().Be("alice", "the vetoed batch must roll back whole");
        }

        // ---- identity fail-closed over the wire (slice-1 fixture) -----------

        [Fact]
        public async Task Set_BeforeAuth_IsRefusedWithNoAuth_NeverExecutes()
        {
            var store = new FakeRespCredentialStore();
            var mutation = new FakeMutationIntentExecutor(BuildModel());
            var services = new ServiceCollection()
                .AddSingleton<IQueryIntentExecutor>(new FakeIntentExecutor(BuildModel()))
                .AddSingleton<IMutationIntentExecutor>(mutation)
                .AddSingleton(new RespWireOptions { EnableWrites = true })
                .BuildServiceProvider();
            var options = new RespWireOptions { RequireAuthentication = true, EnableWrites = true, AllowCleartextAuth = true };

            await using var fixture = await RespFixture.StartAsync(store, services, options, new RespSetCommandHandler());
            await fixture.Client.SendCommandAsync("SET", "users:1", "{\"name\":\"x\"}");
            var reply = await fixture.Client.ReadReplyAsync();

            reply.Should().BeOfType<RespError>().Which.Message.Should().StartWith("NOAUTH");
            mutation.Intents.Should().BeEmpty("an unauthenticated write must never reach the pipeline");
        }


        // ---- table identity and error text ------------------------------------

        [Fact]
        public async Task Writes_ToSameNamedTablesInTwoSchemas_AddressEachTableBySchema()
        {
            // The key names its table unambiguously (sales_users / audit_users), but the intents
            // carried the bare DbName "users", which the pipeline cannot resolve once two schemas
            // hold a table of that name. And DEL grouped its keys by that bare name, folding both
            // tables' keys into one batch against one of them.
            var sales = FakeTable("users", "sales", "sales_users", Col("id", "int", 1, pk: true), Col("name", "varchar", 2));
            var audit = FakeTable("users", "audit", "audit_users", Col("id", "int", 1, pk: true), Col("name", "varchar", 2));
            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(new[] { sales, audit });
            var (executor, services, session) = Arrange(Tenant1, enableWrites: true, model);

            var set = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "audit_users:1", "{\"name\":\"x\"}"), CancellationToken.None);
            var del = await new RespDelCommandHandler().HandleAsync(
                Ctx(services, session, "DEL", "sales_users:1", "audit_users:2"), CancellationToken.None);

            set.Should().BeOfType<RespSimpleString>();
            executor.Intents.Should().ContainSingle().Which.Table.Should().Be("audit.users");
            del.Should().BeOfType<RespInteger>();
            executor.BatchIntents.Select(b => b.Table).Should().BeEquivalentTo(
                new[] { "sales.users", "audit.users" }, "each table's keys go in that table's own batch");
        }

        [Fact]
        public async Task WriteErrors_EchoOnlyTheCallersOwnNames()
        {
            // The table is addressed by its GraphQL name and the column by its GraphQL name. The
            // errors named the table's DbName and the column's database name instead: internal
            // identifiers the caller never sent (invariant 3).
            var table = FakeTable("tbl_people", "dbo", "people",
                Col("id", "int", 1, pk: true),
                new ColumnDto { ColumnName = "col_nick", GraphQlName = "nick", DataType = "varchar", OrdinalPosition = 2 });
            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(new[] { table });
            var (_, services, session) = Arrange(Tenant1, enableWrites: true, model);

            var unknownSet = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "people:1", "{\"nope\":\"x\"}"), CancellationToken.None);
            var badValue = await new RespSetCommandHandler().HandleAsync(
                Ctx(services, session, "SET", "people:1", "{\"nick\":{\"a\":1}}"), CancellationToken.None);
            var unknownHSet = await new RespHSetCommandHandler().HandleAsync(
                Ctx(services, session, "HSET", "people:1", "nope", "x"), CancellationToken.None);

            var messages = new[] { unknownSet, badValue, unknownHSet }
                .Select(r => r.Should().BeOfType<RespError>().Which.Message).ToList();
            messages[0].Should().Contain("unknown column 'nope'");
            messages[1].Should().Contain("column 'nick'");
            messages[2].Should().Contain("unknown column 'nope'");
            messages.Should().OnlyContain(m => !m.Contains("tbl_people") && !m.Contains("col_nick"),
                "the wire carries only names the caller sent");
        }

        // ---- fixtures -------------------------------------------------------

        private static readonly IDictionary<string, object?> Tenant1 =
            new Dictionary<string, object?> { ["tenantId"] = 1 };

        private static (FakeMutationIntentExecutor executor, IServiceProvider services, RespSession session) Arrange(
            IDictionary<string, object?> tenant, bool enableWrites, IDbModel? customModel = null)
        {
            var model = customModel ?? BuildModel();
            var executor = new FakeMutationIntentExecutor(model);
            var services = new ServiceCollection()
                .AddSingleton<IQueryIntentExecutor>(new FakeIntentExecutor(model))
                .AddSingleton<IMutationIntentExecutor>(executor)
                .AddSingleton(new RespWireOptions { EnableWrites = enableWrites })
                .BuildServiceProvider();
            var session = new RespSession(1);
            session.Authenticate(new Dictionary<string, object?>(tenant));
            return (executor, services, session);
        }

        private static RespCommandContext Ctx(IServiceProvider services, RespSession session, params string[] arguments) =>
            new(arguments, session, services, null);

        private static RespSession AuthedSession(IDictionary<string, object?> tenant)
        {
            var session = new RespSession(1);
            session.Authenticate(new Dictionary<string, object?>(tenant));
            return session;
        }

        /// <summary>Wires a writes-enabled handler pipeline over an executor that returns a fixed result — for pinning the AffectedRows contract directly.</summary>
        private static IServiceProvider ServicesWithFixedResult(MutationIntentResult result)
        {
            var model = BuildModel();
            return new ServiceCollection()
                .AddSingleton<IQueryIntentExecutor>(new FakeIntentExecutor(model))
                .AddSingleton<IMutationIntentExecutor>(new FixedResultMutationExecutor(result))
                .AddSingleton(new RespWireOptions { EnableWrites = true })
                .BuildServiceProvider();
        }

        private static IDbModel BuildModel()
        {
            var users = FakeTable("users",
                Col("id", "int", 1, pk: true),
                Col("name", "varchar", 2),
                Col("tenant_id", "int", 3));

            var orderItems = FakeTable("order_items",
                Col("order_id", "int", 1, pk: true),
                Col("line_no", "int", 2, pk: true),
                Col("sku", "varchar", 3));

            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(new[] { users, orderItems });
            model.GetTableFromDbName(Arg.Any<string>()).Returns(ci =>
                model.Tables.First(t => string.Equals(t.DbName, ci.Arg<string>(), StringComparison.OrdinalIgnoreCase)));
            return model;
        }

        private static ColumnDto Col(string name, string type, int ordinal, bool pk = false) =>
            new() { ColumnName = name, GraphQlName = name, DataType = type, OrdinalPosition = ordinal, IsPrimaryKey = pk };

        private static IDbTable FakeTable(string name, params ColumnDto[] columns) =>
            FakeTable(name, "dbo", name, columns);

        private static IDbTable FakeTable(string name, string schema, string graphQlName, params ColumnDto[] columns)
        {
            var t = Substitute.For<IDbTable>();
            t.DbName.Returns(name);
            t.GraphQlName.Returns(graphQlName);
            t.TableSchema.Returns(schema);
            t.Columns.Returns(columns);
            t.KeyColumns.Returns(columns.Where(c => c.IsPrimaryKey));
            return t;
        }
    }

    /// <summary>
    /// A tenant-aware fake mutation executor. It models the mutation pipeline's WHERE narrowing: an
    /// UPDATE/DELETE addresses a row by its positional primary key AND, when the row carries a
    /// <c>tenant_id</c>, only when the intent's <c>tenantId</c> matches — so a write against another
    /// tenant's row simply affects zero rows and leaves the store untouched. Records every intent so
    /// routing, identity propagation and off-by-default behavior are assertable.
    /// </summary>
    internal sealed class FakeMutationIntentExecutor : IMutationIntentExecutor
    {
        private readonly IDbModel _model;
        private readonly Dictionary<string, List<Dictionary<string, object?>>> _store;

        public List<MutationIntent> Intents { get; } = new();

        public FakeMutationIntentExecutor(IDbModel model)
        {
            _model = model;
            _store = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal)
            {
                ["users"] = new()
                {
                    // id 0 pins the "PK value 0" fixture case: reading the update intent's Value as a
                    // count would MISFIRE here (Value == 0 reads as "nothing written" for a real write).
                    Row(("id", 0), ("name", "zero"), ("tenant_id", 1)),
                    Row(("id", 1), ("name", "alice"), ("tenant_id", 1)),
                    Row(("id", 2), ("name", "bob"), ("tenant_id", 1)),
                    Row(("id", 3), ("name", "carol"), ("tenant_id", 2)),
                },
                ["order_items"] = new()
                {
                    Row(("order_id", 10), ("line_no", 2), ("sku", "widget")),
                },
            };
        }

        // IDbModel.TryGetTableFromClientName's rule: "schema.name" resolves exactly; a bare name
        // resolves only when exactly one table carries it, else the write misses.
        private IDbTable ResolveClientName(string clientName)
        {
            var dot = clientName.IndexOf('.');
            if (dot > 0)
            {
                var qualified = _model.Tables.SingleOrDefault(t =>
                    string.Equals(t.TableSchema, clientName[..dot], StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.DbName, clientName[(dot + 1)..], StringComparison.OrdinalIgnoreCase));
                if (qualified is not null)
                    return qualified;
            }
            var bare = _model.Tables.Where(t => string.Equals(t.DbName, clientName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (bare.Count != 1)
                throw new BifrostExecutionError($"table '{clientName}' does not resolve to exactly one table.");
            return bare[0];
        }

        public IReadOnlyDictionary<string, object?>? Row(string table, object pk) =>
            _store[table].FirstOrDefault(r => Token(r["id"]) == Token(pk));

        public IReadOnlyDictionary<string, object?>? CompositeRow(string table, object first, object second) =>
            _store[table].FirstOrDefault(r => Token(r["order_id"]) == Token(first) && Token(r["line_no"]) == Token(second));

        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            Intents.Add(intent);
            var table = ResolveClientName(intent.Table);
            var keyColumns = table.KeyColumns.ToList();
            var rows = _store[table.DbName];

            var match = rows.FirstOrDefault(r =>
                keyColumns.Select((c, i) => Token(r[c.ColumnName]) == Token(intent.PrimaryKey![i])).All(x => x)
                && Visible(r, intent.UserContext));

            var affected = 0;
            if (match is not null)
            {
                if (intent.Action == MutationIntentAction.Update)
                    foreach (var kv in intent.Data)
                        match[kv.Key] = kv.Value;
                else if (intent.Action == MutationIntentAction.Delete)
                    rows.Remove(match);
                affected = 1;
            }

            // Mirror TableMutationPipeline's real return contract (MutationIntentExecutor):
            //  - Update: Value is the KEY on a single-key table (NOT a count), the real count is AffectedRows.
            //  - Delete: Value already IS the affected count; AffectedRows is null.
            // A fake that returned Value=count for updates would hide the very bug these tests pin.
            if (intent.Action == MutationIntentAction.Update)
            {
                var value = keyColumns.Count == 1 ? intent.PrimaryKey![0] : affected;
                return Task.FromResult(new MutationIntentResult { Value = value, AffectedRows = affected });
            }
            return Task.FromResult(new MutationIntentResult { Value = affected });
        }

        /// <summary>
        /// Recorded batch intents, and the switch that makes a batch FAIL midway so atomicity is
        /// observable. A fake that could not fail partway through would make any "the batch rolls
        /// back" assertion vacuous — the loop-per-key implementation would pass it too.
        /// </summary>
        public List<MutationBatchIntent> BatchIntents { get; } = new();

        /// <summary>When set, the batch action at this index throws, as a transformer veto would.</summary>
        public int? FailBatchActionAtIndex { get; set; }

        /// <summary>
        /// Models BatchMutationPipeline: every action runs inside ONE transaction, so a failure
        /// anywhere rolls the whole batch back and the store is left exactly as it was.
        /// </summary>
        public Task<MutationBatchIntentResult> ExecuteBatchAsync(
            MutationBatchIntent intent, CancellationToken cancellationToken = default)
        {
            BatchIntents.Add(intent);
            var table = ResolveClientName(intent.Table);
            var keyColumns = table.KeyColumns.ToList();
            var rows = _store[table.DbName];

            // Snapshot for rollback: the batch commits as a unit or not at all.
            var snapshot = rows.Select(r => new Dictionary<string, object?>(r, StringComparer.Ordinal)).ToList();

            var totalAffected = 0;
            for (var i = 0; i < intent.Actions.Count; i++)
            {
                if (FailBatchActionAtIndex == i)
                {
                    _store[table.DbName] = snapshot; // roll back
                    throw new BifrostExecutionError("batch action vetoed");
                }

                var action = intent.Actions[i];
                var match = rows.FirstOrDefault(r =>
                    keyColumns.All(c =>
                        action.Data.TryGetValue(c.ColumnName, out var v) && Token(r[c.ColumnName]) == Token(v))
                    && Visible(r, intent.UserContext));
                if (match is null)
                    continue;

                if (action.Action == MutationIntentAction.Delete) rows.Remove(match);
                else foreach (var kv in action.Data) match[kv.Key] = kv.Value;
                totalAffected++;
            }

            return Task.FromResult(new MutationBatchIntentResult { TotalAffected = totalAffected });
        }

        private static bool Visible(IReadOnlyDictionary<string, object?> row, IDictionary<string, object?> userContext) =>
            !row.ContainsKey("tenant_id")
            || !userContext.TryGetValue("tenantId", out var tenant)
            || Token(row["tenant_id"]) == Token(tenant);

        private static string Token(object? value) =>
            Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

        private static Dictionary<string, object?> Row(params (string Column, object? Value)[] cells) =>
            cells.ToDictionary(c => c.Column, c => c.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// A mutation executor that ignores the intent and returns a preset <see cref="MutationIntentResult"/>.
    /// Lets a test pin the adapter's reading of the AffectedRows contract itself (e.g. a null AffectedRows
    /// with a nonzero Value must never read as a successful write).
    /// </summary>
    internal sealed class FixedResultMutationExecutor : IMutationIntentExecutor
    {
        private readonly MutationIntentResult _result;

        public FixedResultMutationExecutor(MutationIntentResult result) => _result = result;

        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default) =>
            Task.FromResult(_result);

        public Task<MutationBatchIntentResult> ExecuteBatchAsync(
            MutationBatchIntent intent, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
