using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.OperationId
{
    /// <summary>
    /// Runs a write that carries a caller operation id: claims the id in the store, runs the
    /// write through the mutation pipeline on the same transaction
    /// (<see cref="OperationWriteScope"/>), and records the field's result, so the write and
    /// its record commit together or roll back together.
    /// </summary>
    internal static class OperationIdExecution
    {
        /// <summary>
        /// <see cref="BifrostExecutionError.ErrorCode"/> for an operation id on a mutation that
        /// cannot record one (a sync, delta or filtered update, or a save whose tree reaches a
        /// table that requires approval): refused rather than run without the record the caller
        /// asked for.
        /// </summary>
        public const string UnsupportedCode = "OPERATION_ID_UNSUPPORTED";

        /// <summary>
        /// <see cref="BifrostExecutionError.ErrorCode"/> for an id the caller already recorded
        /// for a different write (another table, verb, target key or arguments): refused, never
        /// replayed and never run, so a client can tell a reused id from a key collision.
        /// </summary>
        public const string ReusedCode = "OPERATION_ID_REUSED";

        /// <summary>
        /// <see cref="BifrostExecutionError.ErrorCode"/> for a write without an operation id to a
        /// table that declares <see cref="MetadataKeys.OperationId.Required"/>: refused before
        /// any transformer runs, so nothing is written.
        /// </summary>
        public const string RequiredCode = "OPERATION_ID_REQUIRED";

        /// <summary>
        /// <see cref="BifrostExecutionError.ErrorCode"/> for an operation id from a caller without
        /// a user id: refused before the claim, so nothing is written. Such callers cannot be
        /// told apart, so a shared id space would answer one with another's recorded result.
        /// </summary>
        public const string AnonymousCode = "OPERATION_ID_ANONYMOUS";

        /// <summary>
        /// The operation id a field carries for <paramref name="table"/>: the
        /// <see cref="OperationIdConfig.Argument"/> argument or the request's
        /// <see cref="OperationIdConfig.Header"/> header. Null when the table does not opt in or
        /// the request carries no id. Both present and different, blank, or longer than
        /// <see cref="OperationIdConfig.MaxLength"/> is refused as an invalid value.
        /// </summary>
        public static string? Resolve(IBifrostFieldContext context, IDbTable table)
        {
            if (OperationIdConfig.ModeOf(table) == OperationIdMode.None)
                return null;

            var fromArgument = context.HasArgument(OperationIdConfig.Argument)
                ? context.GetArgument<string?>(OperationIdConfig.Argument)
                : null;
            var fromHeader = HeaderOf(context);

            if (fromArgument is not null && fromHeader is not null && !string.Equals(fromArgument, fromHeader, StringComparison.Ordinal))
                throw Invalid("The operation id argument and the Idempotency-Key header carry different values.");

            return Validated(fromArgument ?? fromHeader);
        }

        /// <summary>
        /// The operation id a mutation server operation carries: the request's
        /// <see cref="OperationIdConfig.Header"/> header (an operation's arguments are its own,
        /// so there is no <see cref="OperationIdConfig.Argument"/>). Null when <c>:root</c> sets no
        /// mode for operations (<see cref="OperationIdConfig.OperationModeOf"/>) or the request
        /// carries no id; refused with <see cref="RequiredCode"/> when the mode is
        /// <see cref="OperationIdMode.Required"/> and it carries none, before the operation runs.
        /// </summary>
        public static string? ResolveForOperation(IBifrostFieldContext context, IDbModel model)
        {
            var mode = OperationIdConfig.OperationModeOf(model);
            if (mode == OperationIdMode.None)
                return null;
            var id = Validated(HeaderOf(context));
            if (id is null && mode == OperationIdMode.Required)
                throw new BifrostExecutionError("This operation requires an operation id.") { ErrorCode = RequiredCode };
            return id;
        }

        /// <summary>
        /// The operation id a <see cref="MutationIntent"/> carries for <paramref name="table"/>
        /// (<see cref="MutationIntent.OperationId"/>), read by the same rule as a GraphQL field's:
        /// null when the table does not opt in or the intent carries none, refused when blank or
        /// longer than <see cref="OperationIdConfig.MaxLength"/>.
        /// </summary>
        public static string? ResolveForIntent(IDbTable table, string? operationId)
            => OperationIdConfig.ModeOf(table) == OperationIdMode.None ? null : Validated(operationId);

        private static string? HeaderOf(IBifrostFieldContext context)
            => context.UserContext.TryGetValue(OperationIdConfig.UserContextKey, out var header) ? header as string : null;

        private static string? Validated(string? id)
        {
            if (id is null)
                return null;
            if (string.IsNullOrWhiteSpace(id))
                throw Invalid("An operation id must not be blank.");
            if (id.Length > OperationIdConfig.MaxLength)
                throw Invalid($"An operation id must be at most {OperationIdConfig.MaxLength} characters.");
            return id;
        }

        /// <summary>
        /// Answers a retry of a recorded write, or claims <paramref name="operationId"/> for
        /// <paramref name="field"/> (the mutation field's response name, see
        /// <see cref="FieldOf"/>), runs <paramref name="write"/> inside one operation scope, and
        /// records its result. A write that throws rolls the claim back with it, so a failed write
        /// leaves no record. Each field of a request is its own record, so one id sent for a
        /// request of several mutation fields records, and replays, each field.
        ///
        /// <para>When the caller already holds a committed record for the id,
        /// <paramref name="authorizeReplay"/> runs first (it throws to refuse, so a refused
        /// caller never learns whether the record matches). With the same
        /// <paramref name="fingerprint"/> the recorded result is returned: no write, transformer
        /// or hook runs. A record with a different fingerprint is refused with
        /// <see cref="ReusedCode"/>.</para>
        ///
        /// <para>An attempt claims before it reads: a claim that succeeds proves no committed
        /// record exists, so a new write reads nothing. A claim that fails on the store's unique
        /// key means a record is committed; that attempt rolls back and runs once more in a fresh
        /// transaction, which reads the record and answers (replay or <see cref="ReusedCode"/>).
        /// So every request reads its record at most once. A read cannot go first and serve the
        /// waiter below: Postgres never makes a read, locking or not, wait on another
        /// transaction's uncommitted insert, so it returns nothing and the waiter must read again.</para>
        ///
        /// <para>Two requests claiming one id at once: the second's claim waits on the first's
        /// uncommitted record. If the first rolls back, the waiting claim succeeds in place and the
        /// second writes. If the first commits, the claim fails and the second answers from the
        /// committed record as above. A claim that conflicts again after the read found no record
        /// (only when the store carries an extra unique key, or a record vanished) is refused as a
        /// plain <see cref="BifrostExecutionError.ConflictCode"/> that names no store constraint.</para>
        ///
        /// <para>Three requests claiming one id while the first rolls back: the two waiting claims
        /// can deadlock on MySQL. The victim runs once more in a fresh transaction, where its claim
        /// waits on the survivor's and then proceeds as above. A second deadlock is not retried.</para>
        /// </summary>
        public static async Task<object?> ExecuteAsync(
            IDbModel model, IDbConnFactory connFactory, IDictionary<string, object?> userContext,
            string operationId, string field, OperationFingerprint fingerprint, Action authorizeReplay,
            Func<OperationWriteScope, Task<object?>> write, CancellationToken cancellationToken)
        {
            // ModelConfigValidator refuses a model whose opted-in tables have no store, so a miss
            // here is a model that skipped validation: fail closed rather than write unrecorded.
            var store = OperationIdConfig.FindStore(model)
                ?? throw new BifrostExecutionError("The operation id could not be recorded, so the write did not run.");
            var key = new OperationRecordKey(OwnerOf(model, userContext), operationId, field);
            var dialect = connFactory.Dialect;

            var claimLost = false;
            var claimDeadlocked = false;
            var deadlockRetried = false;
            var lastAttempt = false;
            while (true)
            {
                claimLost = claimDeadlocked = false;
                try
                {
                    return await RunOnceAsync(lastAttempt);
                }
                catch (BifrostExecutionError) when (claimLost)
                {
                    // The id holds a committed record: an earlier request's, or a concurrent one's
                    // this claim waited on. This transaction is spent (Postgres has aborted it), so
                    // a fresh one reads the record: replayed, or refused as reused.
                    lastAttempt = true;
                }
                catch (BifrostExecutionError) when (claimDeadlocked)
                {
                    // Two claims waited on a third that rolled back: InnoDB grants both a shared
                    // lock on the released key, both then need the exclusive one, and this one was
                    // chosen as the deadlock victim (MySQL 1213). The survivor is still running, so
                    // a fresh attempt waits on its claim like any second claim would.
                    deadlockRetried = true;
                }
            }

            Task<object?> RunOnceAsync(bool lastAttempt) => OperationWriteScope.RunAsync(connFactory, async scope =>
            {
                // Only the attempt after a lost claim reads: it knows a record was committed.
                if (lastAttempt
                    && await OperationIdStore.FindAsync(
                        store, dialect, scope.Connection, scope.Transaction, key, cancellationToken) is { } recorded)
                {
                    // Authorization first: a caller the policy now refuses gets the live refusal
                    // for this request, never OPERATION_ID_REUSED, so a refused caller cannot
                    // learn which of its own ids hold a record for another write.
                    authorizeReplay();
                    if (recorded.Fingerprint != fingerprint)
                        throw new BifrostExecutionError("This operation id was already used for a different write.")
                        {
                            ErrorCode = ReusedCode,
                        };
                    return RecordedResult(recorded.ResultJson);
                }
                try
                {
                    await OperationIdStore.ClaimAsync(
                        store, dialect, scope.Connection, scope.Transaction, key, fingerprint, cancellationToken);
                }
                catch (Exception ex) when (BifrostExecutionError.IsUniqueViolation(ex))
                {
                    if (!lastAttempt)
                    {
                        claimLost = true;
                        throw;
                    }
                    // No record answers this claim, so the conflict is on the store itself. The
                    // driver error names a constraint of the hidden store: keep it off the wire.
                    throw new BifrostExecutionError(BifrostExecutionError.ConflictMessage, ex)
                    {
                        ErrorCode = BifrostExecutionError.ConflictCode,
                    };
                }
                catch (Exception ex) when (!deadlockRetried && IsDeadlock(ex))
                {
                    claimDeadlocked = true;
                    throw;
                }
                var result = await write(scope);
                await OperationIdStore.RecordResultAsync(
                    store, dialect, scope.Connection, scope.Transaction, key,
                    CanonicalJson.Serialize(result), cancellationToken);
                return result;
            }, cancellationToken);
        }

        /// <summary>The response name a field's record is keyed by: its alias, else its name.</summary>
        internal static string FieldOf(IBifrostFieldContext context) => context.FieldAlias ?? context.FieldName;

        /// <summary>
        /// Whether <paramref name="ex"/> (or an inner exception) is a driver error saying the
        /// database chose this transaction as a deadlock victim. Read from the driver's code, never
        /// its text, so an error that only mentions a deadlock is not retried: SqlState
        /// <c>40001</c> (MySQL 1213) or <c>40P01</c> (PostgreSQL), and for SQL Server, which
        /// reports no SqlState, error 1205 in <see cref="Exception.Data"/>. Read through
        /// <see cref="DbException"/> because this assembly references no driver.
        /// </summary>
        internal static bool IsDeadlock(Exception ex)
        {
            for (var current = ex; current is not null; current = current.InnerException)
            {
                if (current is DbException { SqlState: SerializationFailureSqlState or DeadlockDetectedSqlState })
                    return true;
                if (current is DbException { SqlState: null } db
                    && db.Data[SqlServerErrorNumberKey] is SqlServerDeadlockVictimNumber)
                    return true;
            }
            return false;
        }

        /// <summary>SQLSTATE 40001, which MySQL reports for deadlock error 1213.</summary>
        private const string SerializationFailureSqlState = "40001";

        /// <summary>PostgreSQL SQLSTATE 40P01 <c>deadlock_detected</c>.</summary>
        private const string DeadlockDetectedSqlState = "40P01";

        /// <summary>
        /// The <see cref="Exception.Data"/> key under which Microsoft.Data.SqlClient's
        /// <c>SqlException</c> carries the server error number.
        /// </summary>
        private const string SqlServerErrorNumberKey = "HelpLink.EvtID";

        /// <summary>SQL Server error 1205: the transaction was chosen as the deadlock victim.</summary>
        private const string SqlServerDeadlockVictimNumber = "1205";

        /// <summary>
        /// Adds every module argument a field carries to a fingerprint's
        /// <paramref name="arguments"/>, under <c>module:</c>-prefixed names, except the operation
        /// id itself: two requests that differ in any module argument differ.
        /// </summary>
        internal static void AddModuleArguments(
            Dictionary<string, object?> arguments, IReadOnlyDictionary<string, object?> moduleArguments)
        {
            foreach (var (key, value) in moduleArguments)
            {
                if (key != OperationIdModuleApi.ContextKey)
                    arguments["module:" + key] = value;
            }
        }

        /// <summary>
        /// The authorization a replayed write still passes, per write it recorded: the policy's
        /// table action and column write refusals (<see cref="PolicyMutationTransformer.Refuse"/>)
        /// for <paramref name="action"/> over the columns <paramref name="input"/> writes (its key
        /// from <paramref name="primaryKeyValues"/> when given). An upsert recorded only its verb,
        /// not which branch ran, so it must pass both the create and the update check. Row-level
        /// checks (row scope, self deny, tenant filter) need the row and the chain, which a replay
        /// does not run; the record's owner key already confines it to the caller and tenant that
        /// wrote it. A batch asks this per action and a save per tree node. The input is rekeyed
        /// from GraphQL field names to column names first, as the live chain does in
        /// <see cref="MutationTransformersWrap.TransformAsync"/>: the policy names columns, so a
        /// column whose name differs from its field would otherwise escape its refusal.
        /// </summary>
        internal static void AuthorizeReplay(
            IDbTable table, ITypeMapper typeMapper, MutationAction action, IReadOnlyDictionary<string, object?> input,
            IReadOnlyList<object?>? primaryKeyValues, IDictionary<string, object?> userContext)
        {
            var data = DbParameterBinder.ToDbColumnKeys(table, action == MutationAction.Insert
                ? input
                : MutationArgumentBinder.SplitProperties(table, input, primaryKeyValues).data);
            MutationType[] checks = action switch
            {
                MutationAction.Insert => [MutationType.Insert],
                MutationAction.Update => [MutationType.Update],
                MutationAction.Delete => [MutationType.Delete],
                MutationAction.Upsert => [MutationType.Insert, MutationType.Update],
                _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
            };
            foreach (var check in checks)
                PolicyMutationTransformer.Refuse(table, typeMapper, check, data, userContext)?.ThrowIfDenied();
        }

        /// <summary>
        /// Who owns an id as the store keys it: the tenant claim the read and write paths scope
        /// by (<see cref="TenantFilterTransformer.ResolveTenantContextKey"/>), empty when the
        /// caller has none, and the caller's user id
        /// (<see cref="MetadataKeys.Auth.DefaultUserIdContextKey"/>). A caller without a user id
        /// is refused with <see cref="AnonymousCode"/>, and either claim that is not a single
        /// value is refused: recording under a shared or guessed owner would let one caller's id
        /// answer another's.
        /// </summary>
        internal static OperationOwner OwnerOf(IDbModel model, IDictionary<string, object?> userContext)
        {
            var tenant = TenantFilterTransformer.ReadTenantValue(model, userContext) ?? string.Empty;
            var caller = ScalarClaim(userContext, MetadataKeys.Auth.DefaultUserIdContextKey, "user id");
            if (string.IsNullOrWhiteSpace(caller))
                throw new BifrostExecutionError("An operation id needs a caller with a user id.")
                {
                    ErrorCode = AnonymousCode,
                };
            return new(tenant, caller);
        }

        private static string ScalarClaim(IDictionary<string, object?> userContext, string key, string claimName)
        {
            if (!userContext.TryGetValue(key, out var value) || value is null)
                return string.Empty;
            return value switch
            {
                string s => s,
                Guid g => g.ToString("D"),
                IConvertible c when value is not System.Collections.IEnumerable => c.ToString(CultureInfo.InvariantCulture),
                _ => throw new BifrostExecutionError($"The caller's {claimName} is not a single value, so the operation id cannot be recorded.")
                {
                    ErrorCode = BifrostExecutionError.AccessDeniedCode,
                },
            };
        }

        /// <summary>
        /// The CLR value of a result recorded by <see cref="CanonicalJson"/>: text, a whole
        /// number as <see cref="int"/> or <see cref="long"/>, any other number as
        /// <see cref="decimal"/> (<see cref="double"/> past its range), a boolean, or null. The
        /// resolver coerces it to the field's scalar exactly as it coerced the original result, so
        /// the replay serializes as the write did. A server operation's object result replays as a
        /// dictionary whose keys match field names case-insensitively (a returned object's
        /// properties were recorded under their CLR names), and a list as a list.
        /// </summary>
        internal static object? RecordedResult(string resultJson)
        {
            using var document = System.Text.Json.JsonDocument.Parse(resultJson);
            return Replayed(document.RootElement);
        }

        private static object? Replayed(System.Text.Json.JsonElement value) => value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Null => null,
            System.Text.Json.JsonValueKind.String => value.GetString(),
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            System.Text.Json.JsonValueKind.Number when value.TryGetInt32(out var i) => i,
            System.Text.Json.JsonValueKind.Number when value.TryGetInt64(out var l) => l,
            System.Text.Json.JsonValueKind.Number when value.TryGetDecimal(out var d) => d,
            System.Text.Json.JsonValueKind.Number => value.GetDouble(),
            System.Text.Json.JsonValueKind.Array => value.EnumerateArray().Select(Replayed).ToList(),
            System.Text.Json.JsonValueKind.Object => value.EnumerateObject().ToDictionary(
                p => p.Name, p => Replayed(p.Value), StringComparer.OrdinalIgnoreCase),
            _ => throw new BifrostExecutionError("The recorded operation result cannot be replayed."),
        };

        private static BifrostExecutionError Invalid(string message)
            => new(message) { ErrorCode = BifrostExecutionError.InvalidValueCode };
    }

    /// <summary>The owner an operation id is recorded under: tenant (empty when absent) and the caller's user id.</summary>
    internal readonly record struct OperationOwner(string Tenant, string Caller);
}
