using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Auth;

namespace BifrostQL.Core.Modules;

/// <summary>
/// The type of mutation operation.
/// </summary>
public enum MutationType
{
    Insert,
    Update,
    Delete
}

/// <summary>
/// Result of a mutation transformation.
/// </summary>
public sealed class MutationTransformResult
{
    /// <summary>
    /// The transformed mutation type. May differ from original (e.g., DELETE → UPDATE for soft-delete).
    /// </summary>
    public required MutationType MutationType { get; init; }

    /// <summary>
    /// The transformed data dictionary.
    /// </summary>
    public required Dictionary<string, object?> Data { get; init; }

    /// <summary>
    /// Error messages. If any, mutation is aborted.
    /// </summary>
    public string[] Errors { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Classification for <see cref="Errors"/>, propagated onto the
    /// <see cref="BifrostQL.Core.Resolvers.BifrostExecutionError"/> the pipeline
    /// throws so every transport gate maps the abort by its CONDITION, not by op
    /// class. An access-denial rejection (policy action/column write-deny) sets
    /// <see cref="BifrostQL.Core.Resolvers.BifrostExecutionError.AccessDeniedCode"/>
    /// so a policy-denied WRITE surfaces the SAME status as the read-side deny
    /// (the single-funnel-needs-condition-tagging lesson). A value the column's type
    /// cannot hold sets <see cref="BifrostQL.Core.Resolvers.BifrostExecutionError.InvalidValueCode"/>,
    /// the code the database's own refusal maps to, as does a name outside an enum and a
    /// concurrency token that is missing or unreadable. A state transition the row's stored state
    /// or the caller's grants do not permit sets
    /// <see cref="BifrostQL.Core.Resolvers.BifrostExecutionError.ValidationFailedCode"/>. A declared
    /// validation rule leaves it null (a published contract: <c>@bifrostql/react</c>'s
    /// <c>validationCode</c> answers the same), and so does a fault of the model or the host —
    /// a caller's code must never be blanket-stamped over one (that would mask a genuine INTERNAL).
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Additional filter to apply (e.g., for soft-delete to add deleted_at IS NULL to UPDATE/DELETE).
    /// </summary>
    public TableFilter? AdditionalFilter { get; init; }

    public StateTransitionInfo? StateTransition { get; init; }

    /// <summary>
    /// When true, the write affecting zero rows is a concurrency CONFLICT, not a
    /// silent no-op. The optimistic-concurrency transformer sets this after ANDing a
    /// version-token predicate into the UPDATE WHERE: a zero-row result then means the
    /// stored token no longer matches (a lost update), so the executor raises a
    /// CONFLICT error. Left false for tenant/policy/soft-delete out-of-scope updates,
    /// which legitimately affect zero rows and must stay silent.
    /// </summary>
    public bool ConflictOnNoRows { get; init; }

    /// <summary>
    /// Set by the wrap on an insert into a <c>policy-write-scope</c> table that binds the
    /// caller: the check the insert path runs right after its statement, against the row as
    /// written (<see cref="EnsureInsertedRowInScopeAsync"/>). Only the engine sets it.
    /// </summary>
    internal WriteScopeGuard.InsertedRowCheck? InsertedRowCheck { get; init; }

    /// <summary>
    /// Set by <see cref="PolicyMutationTransformer"/> on an update that writes a
    /// <c>policy-self-deny</c> column: the rule the wrap enforces after the chain
    /// (<see cref="SelfDenyGuard"/>). The chain's own result carries it on, so a run of updates knows
    /// that its rows were judged. Only the engine sets it.
    /// </summary>
    internal SelfDenyRule? SelfDeny { get; init; }

    /// <summary>
    /// Set by <see cref="AuditMutationTransformer"/> on an update left with nothing to set once the
    /// server's own columns are dropped. The wrap turns it into the
    /// <see cref="Resolvers.MutationArgumentBinder.NoUpdateColumnsCode"/> refusal after every other
    /// check, so that code always means the caller was allowed the write. Only the engine sets it.
    /// </summary>
    internal bool NothingToSet { get; init; }

    /// <summary>
    /// Every single-row insert path calls this right after its INSERT and before the
    /// in-transaction hooks: a row outside the caller's write scope throws <c>ACCESS_DENIED</c>,
    /// rolling the write back. No-op when the table has no write scope for this caller.
    /// </summary>
    internal async ValueTask EnsureInsertedRowInScopeAsync(IReadOnlyDictionary<string, object?> data, object? identity, int affectedRows)
    {
        if (InsertedRowCheck is not null)
            await InsertedRowCheck.EnsureInScopeAsync(data, identity, affectedRows);
        if (SelfDenyInsertCheck is not null)
            await SelfDenyInsertCheck.EnsureNotOwnAsync(data, identity, affectedRows);
    }

    /// <summary>
    /// Set by the wrap on an insert into a <c>policy-self-deny</c> table by a caller with a user
    /// id: the check the insert path runs right after its statement, refusing a row that is the
    /// caller's own and carries a self-deny field (<see cref="SelfDenyGuard.InsertCheck"/>).
    /// Only the engine sets it.
    /// </summary>
    internal SelfDenyGuard.InsertCheck? SelfDenyInsertCheck { get; init; }

    /// <summary>
    /// Aborts the mutation when the transformer chain reported <see cref="Errors"/>,
    /// throwing a <see cref="BifrostQL.Core.Resolvers.BifrostExecutionError"/> that
    /// carries <see cref="ErrorCode"/>. No-op when there are no errors.
    ///
    /// EVERY mutation execution path (single-row pipeline, batch pipeline, tree-sync,
    /// the file resolvers) MUST funnel its "non-empty Errors → throw" step through this
    /// one method rather than hand-rolling the throw. The ErrorCode is the CONDITION
    /// signal every transport funnel maps on (policy/tenant denial → the denied wire
    /// status); a hand-rolled `throw new BifrostExecutionError(string.Join(...))` that
    /// forgets `{ ErrorCode = ... }` silently downgrades a denial to a generic INTERNAL
    /// on one op class — exactly the cross-op-class divergence
    /// .claude/rules/protocol-adapter-security.md rule 10 exists to prevent, and a bug
    /// that recurred independently across the batch and file-resolver paths. Centralising
    /// it here makes the code impossible to forget.
    /// </summary>
    public void ThrowIfDenied()
    {
        if (Errors.Length == 0)
            return;
        throw new Resolvers.BifrostExecutionError(Resolvers.RefusalText.Join(Errors))
        {
            ErrorCode = ErrorCode,
            IsDeclaredRefusal = DeclaredRefusal,
            IsValueRefusal = RefusesValue,
        };
    }

    /// <summary>
    /// True when the refusal is of a value the caller sent
    /// (<see cref="Resolvers.BifrostExecutionError.IsValueRefusal"/>). Only the engine sets it.
    /// </summary>
    internal bool RefusesValue { get; init; }

    /// <summary>
    /// True when <see cref="ErrorCode"/> is one the model declares for the refusal
    /// (<see cref="Resolvers.BifrostExecutionError.IsDeclaredRefusal"/>). Only the engine sets it.
    /// </summary>
    internal bool DeclaredRefusal { get; init; }
}

/// <summary>
/// Transforms mutations before execution. Can change the mutation type itself,
/// rewrite the data, add filters, or reject with errors.
/// Example: Convert DELETE to UPDATE for soft-delete.
/// </summary>
public interface IMutationTransformer
{
    /// <summary>
    /// Priority for transformer ordering. Lower = applied first. Bands (see
    /// Modules/README.md): 0-99 security, 100-199 data filtering, 200+ app.
    ///
    /// ORDERING INVARIANT: <see cref="MutationTransformersWrap.TransformAsync"/>
    /// re-evaluates <see cref="AppliesTo"/> against the CURRENT mutation type each
    /// iteration. <c>SoftDeleteMutationTransformer</c> (priority 100) rewrites
    /// DELETE→UPDATE, so any transformer with priority &gt; 100 that gates on
    /// <see cref="MutationType.Delete"/> will never fire on a soft-deleted row.
    /// A transformer that must observe deletes MUST sit below priority 100 (this is
    /// why <c>AuditMutationTransformer</c> is at 50). Covered by
    /// MutationTransformerCompositionTests.
    /// </summary>
    int Priority { get; }

    /// <summary>
    /// Determines if this transformer applies to the given table and mutation type.
    /// </summary>
    bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context);

    /// <summary>
    /// Transforms the mutation. Can change type, data, or add filters.
    /// </summary>
    ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context);

    /// <summary>
    /// True when this transformer must read through the write's own connection and
    /// transaction (<see cref="MutationTransformContext.Connection"/>) on
    /// <paramref name="table"/>. The bulk set-based batch fast path transforms every row
    /// before it writes any, so a table for which any transformer answers true is kept on the
    /// per-row batch path, unless that transformer also answers
    /// <see cref="ChecksBatchBeforeWriting"/>; the fast path then transforms the rows inside
    /// the write's transaction, and the context carries it.
    /// Must use the same predicate the transformer's own body uses to decide whether it
    /// reads (the hook-applicability rule in AGENTS.md). Defaults to false: a transformer
    /// that never touches <see cref="MutationTransformContext.Connection"/> needs nothing.
    /// <para>A transformer that reads through the context without declaring it still sees the
    /// batch's earlier rows: from the first such read on, the rows are judged and written one by
    /// one. Declaring it saves the judgement that is thrown away.</para>
    /// </summary>
    bool RequiresWriteTransaction(IDbTable table) => false;

    /// <summary>
    /// True when what this transformer reads through the write's transaction on
    /// <paramref name="table"/> does not depend on the rows the same batch writes, so it may
    /// judge every row of a batch before the first one is written. A true answer lets the bulk
    /// set-based batch fast path run it inside the write's transaction. A row it refuses there is
    /// judged again on the per-row path, in document order. Asked only where
    /// <see cref="RequiresWriteTransaction"/> is true; defaults to false.
    /// </summary>
    bool ChecksBatchBeforeWriting(IDbTable table) => false;
}

/// <summary>
/// Context for mutation transformations.
/// </summary>
public sealed class MutationTransformContext
{
    public required IDbModel Model { get; init; }
    public required IDictionary<string, object?> UserContext { get; init; }
    public IReadOnlyDictionary<string, object?>? CurrentRow { get; init; }
    public IServiceProvider? Services { get; init; }

    /// <summary>
    /// The connection the write itself runs on. Every transformer chain run on a write
    /// path — single-row insert/update/delete/upsert, the per-row batch path, the
    /// filtered set-update, tree-sync, and the row-scope probe that precedes a state
    /// load — happens INSIDE the write's transaction and receives it here, so a guard
    /// can read (and lock) state that commits or rolls back with the write instead of
    /// opening a second connection that can neither see uncommitted rows of the same
    /// mutation nor hold a lock across it. Null only where no write transaction exists
    /// yet: the bulk set-based batch fast path builds its plan before its transaction
    /// opens, unless a transformer declares
    /// <see cref="IMutationTransformer.RequiresWriteTransaction"/> for the table, and a
    /// context a caller constructs by hand.
    /// </summary>
    public DbConnection? Connection
    {
        get
        {
            NoteUndeclaredRead();
            return _connection;
        }
        init => _connection = value;
    }

    private readonly DbConnection? _connection;

    /// <summary>
    /// The ADO.NET transaction of the write, set on every command a transformer issues on
    /// <see cref="Connection"/>. Null on tree-sync even though <see cref="Connection"/> is
    /// set: that path manages its transaction with SQL <c>BEGIN</c>/<c>COMMIT</c> on the
    /// connection, so commands run on the connection's ambient transaction and there is
    /// no <see cref="DbTransaction"/> object to pass.
    /// </summary>
    public DbTransaction? Transaction
    {
        get
        {
            NoteUndeclaredRead();
            return _transaction;
        }
        init => _transaction = value;
    }

    private readonly DbTransaction? _transaction;

    /// <summary>The write's SQL dialect; set whenever <see cref="Connection"/> is.</summary>
    public ISqlDialect? Dialect
    {
        get
        {
            // Missing where the connection is: a transformer may ask for either first.
            if (_dialect is null)
                NoteUndeclaredRead();
            return _dialect;
        }
        init => _dialect = value;
    }

    private readonly ISqlDialect? _dialect;

    /// <summary>The write's cancellation token, for commands a transformer issues.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Reads the named <paramref name="columns"/> of the row of <paramref name="table"/>
    /// matching <paramref name="keyColumns"/> (an AND of column equalities, database
    /// column names) inside the write's transaction, taking the dialect's update lock
    /// (<see cref="ISqlDialect.UpdateLockTableHint"/> / <see cref="ISqlDialect.UpdateLockClause"/>;
    /// SQLite serializes writers and emits neither) so the row cannot change before the
    /// write commits. Returns null when no row matches. The predicate is exactly the
    /// supplied columns — it is NOT narrowed by tenant/policy scope, so a guard that
    /// answers the caller from the result must apply its own scope (as the tenant
    /// foreign-key check compares the tenant column) and must answer a missing row and
    /// an out-of-scope row identically. Throws when the context carries no write
    /// transaction (see <see cref="Connection"/>), never reads outside it.
    /// </summary>
    public Task<IReadOnlyDictionary<string, object?>?> LoadRowForUpdateAsync(
        IDbTable table,
        IReadOnlyCollection<string> columns,
        IReadOnlyDictionary<string, object?> keyColumns)
        => LoadScopedRowForUpdateAsync(table, columns, keyColumns, rowScope: null);

    /// <summary>
    /// <see cref="LoadRowForUpdateAsync"/>
    /// narrowed to <paramref name="rowScope"/>: null for a row outside it, as for a missing one.
    /// </summary>
    internal Task<IReadOnlyDictionary<string, object?>?> LoadScopedRowForUpdateAsync(
        IDbTable table,
        IReadOnlyCollection<string> columns,
        IReadOnlyDictionary<string, object?> keyColumns,
        TableFilter? rowScope)
    {
        if (Connection is null || Dialect is null)
            throw new Resolvers.BifrostExecutionError(
                "This mutation path does not run its transformers inside the write transaction.");
        return Resolvers.MutationCommandExecutor.LoadRowByKey(
            Connection, Transaction, Dialect, table, columns,
            new Dictionary<string, object?>(keyColumns, StringComparer.OrdinalIgnoreCase),
            forUpdate: true, CancellationToken, rowScope);
    }

    /// <summary>
    /// Reads the named <paramref name="columns"/> of a row the write REFERENCES (a foreign-key
    /// parent), matched by <paramref name="keyColumns"/>, inside the write's transaction under
    /// the dialect's reference lock (<see cref="ISqlDialect.ReferenceLockTableHint"/> /
    /// <see cref="ISqlDialect.ReferenceLockClause"/>): the row cannot be deleted or have
    /// <paramref name="columns"/> changed before the write commits, yet other writes that
    /// reference the same row are not blocked (PostgreSQL <c>FOR KEY SHARE</c> / <c>FOR SHARE</c>,
    /// MySQL <c>FOR SHARE</c>; SQL Server keeps <c>UPDLOCK</c>). <paramref name="keyColumnsOnly"/>
    /// says every column the caller relies on is part of the row's primary key, so only a key
    /// change or a delete has to be blocked. Scope and null handling as
    /// <see cref="LoadRowForUpdateAsync"/>. Use <see cref="LoadRowForUpdateAsync"/> for the row
    /// the write itself changes.
    /// </summary>
    public Task<IReadOnlyDictionary<string, object?>?> LoadReferencedRowAsync(
        IDbTable table,
        IReadOnlyCollection<string> columns,
        IReadOnlyDictionary<string, object?> keyColumns,
        bool keyColumnsOnly)
    {
        if (Connection is null || Dialect is null)
            throw new Resolvers.BifrostExecutionError(
                "This mutation path does not run its transformers inside the write transaction.");
        return Resolvers.MutationCommandExecutor.LoadRowByKeyLocked(
            Connection, Transaction, Dialect, table, columns,
            new Dictionary<string, object?>(keyColumns, StringComparer.OrdinalIgnoreCase),
            (Dialect.ReferenceLockTableHint, Dialect.ReferenceLockClause(keyColumnsOnly)), CancellationToken);
    }

    /// <summary>
    /// Copies this context, replacing only what is supplied. Every pipeline that derives
    /// a per-action context (current row, module arguments, the write transaction) goes
    /// through here so no derived context silently drops a member the base carried.
    /// </summary>
    internal MutationTransformContext With(
        IReadOnlyDictionary<string, object?>? currentRow = null,
        IReadOnlyDictionary<string, object?>? moduleArguments = null,
        (DbConnection Connection, DbTransaction? Transaction, ISqlDialect Dialect, CancellationToken CancellationToken)? write = null,
        IDictionary<string, object?>? mutationState = null)
        => new()
        {
            MutationState = mutationState ?? MutationState,
            Model = Model,
            UserContext = UserContext,
            CurrentRow = currentRow ?? CurrentRow,
            Services = Services,
            ModuleArguments = moduleArguments ?? ModuleArguments,
            RestoreSoftDeleted = RestoreSoftDeleted,
            RestoreHardDeleted = RestoreHardDeleted,
            RecordsOperationId = RecordsOperationId,
            Operation = Operation,
            Connection = write?.Connection ?? _connection,
            Transaction = write is { } w ? w.Transaction : _transaction,
            Dialect = write?.Dialect ?? _dialect,
            CancellationToken = write?.CancellationToken ?? CancellationToken,
            _verifiedReferences = _verifiedReferences,
            _acceptedReferences = _acceptedReferences,
            _storedRowRead = _storedRowRead,
            WriteRunScope = WriteRunScope,
            StagedVersion = StagedVersion,
            LockedRow = LockedRow,
            RequiredScope = RequiredScope,
            ReadsRowScopeOnly = ReadsRowScopeOnly,
            SkipsApplicationBand = SkipsApplicationBand,
        };

    /// <summary>
    /// Set while a batch's updates and deletes are planned to be written together: the write scope
    /// then puts its condition on the shared statement and leaves its question about the stored rows
    /// to <see cref="WriteScopeGuard.WriteRunScope"/>, which asks it for the whole run. Null on every
    /// other path, where <see cref="WriteScopeGuard.EvaluateAsync"/> reads the row itself.
    /// </summary>
    internal WriteScopeGuard.WriteRunScope? WriteRunScope { get; private set; }

    /// <summary>This context, leaving the write scope's row reads to <paramref name="scope"/>.</summary>
    internal MutationTransformContext WithWriteRunScope(WriteScopeGuard.WriteRunScope scope)
    {
        var copy = With();
        copy.WriteRunScope = scope;
        return copy;
    }

    /// <summary>
    /// Set while one update of a batch is planned for a statement other rows share: takes the row's
    /// concurrency check over from <see cref="ConcurrencyMutationTransformer"/>. Null on every other path,
    /// where that check is part of the write's filter.
    /// </summary>
    internal StagedVersionGuard? StagedVersion { get; private set; }

    /// <summary>This context for one planned row, whose concurrency check <paramref name="guard"/> may take.</summary>
    internal MutationTransformContext WithStagedVersion(StagedVersionGuard guard)
    {
        var copy = With();
        copy.StagedVersion = guard;
        return copy;
    }

    /// <summary>
    /// Set while one update of a batch is judged before any is written: the stored row, already locked,
    /// with every column its state machine reads (<see cref="StateRunGuard"/>). Null on every other path,
    /// where <see cref="StateMachineMutationTransformer"/> reads the row itself.
    /// </summary>
    internal IReadOnlyDictionary<string, object?>? LockedRow { get; private set; }

    /// <summary>This context for one planned row that is already read and locked.</summary>
    internal MutationTransformContext WithLockedRow(IReadOnlyDictionary<string, object?> row)
    {
        var copy = With();
        copy.LockedRow = row;
        return copy;
    }

    // The parent rows a check has read, locked and accepted while a batch's rows are judged
    // together. Null on every other path.
    private HashSet<string>? _verifiedReferences;
    // The same rows, once each where they can be told apart, for the question after the write.
    private List<(IDbTable Parent, IReadOnlyDictionary<string, object?> Key)>? _acceptedReferences;

    /// <summary>
    /// The parent rows accepted in this phase. The write that follows must ask about them once more
    /// (<see cref="TenantForeignKeyMutationTransformer.AcceptedReferencesHoldAsync"/>): a lock keeps
    /// other transactions out, not a trigger of the written table that moves a parent.
    /// </summary>
    internal IReadOnlyList<(IDbTable Parent, IReadOnlyDictionary<string, object?> Key)> AcceptedReferences
        => _acceptedReferences ?? (IReadOnlyList<(IDbTable, IReadOnlyDictionary<string, object?>)>)Array.Empty<(IDbTable, IReadOnlyDictionary<string, object?>)>();

    /// <summary>
    /// This context, remembering accepted parent rows (<see cref="ReferenceVerified"/>). Only for
    /// the phase of a batch that judges every row before it writes any: the locks taken in it keep
    /// other transactions from changing an accepted parent, and this one writes nothing until the
    /// phase ends. Never for a context that sees a write between two checks.
    /// </summary>
    internal MutationTransformContext WithVerifiedReferences()
    {
        var copy = With();
        copy._verifiedReferences = new HashSet<string>(StringComparer.Ordinal);
        copy._acceptedReferences = new();
        copy._storedRowRead = new System.Runtime.CompilerServices.StrongBox<bool>();
        return copy;
    }

    /// <summary>
    /// This context for a phase that judges several rows before it writes any, telling afterwards
    /// whether an answer rests on a stored row (<see cref="StoredRowRead"/>).
    /// </summary>
    internal MutationTransformContext WithStoredRowTracking()
    {
        var copy = With();
        copy._storedRowRead = new System.Runtime.CompilerServices.StrongBox<bool>();
        return copy;
    }

    // Shared by every context the phase's rows are judged with. Null on every other path.
    private System.Runtime.CompilerServices.StrongBox<bool>? _storedRowRead;

    /// <summary>
    /// Records that a row's answer rests on a stored row of the written table, which an earlier
    /// row of the batch (or its trigger) may still write.
    /// </summary>
    internal void NoteStoredRowRead()
    {
        if (_storedRowRead is { } read)
            read.Value = true;
    }

    // Set by the wrap while a host's transformer runs that did not declare its reads for the table.
    private bool _readIsUndeclared;

    private void NoteUndeclaredRead()
    {
        if (_readIsUndeclared)
            NoteStoredRowRead();
    }

    /// <summary>
    /// Called by the wrap before each transformer, and with null after it: while a host's
    /// transformer that does not declare <see cref="IMutationTransformer.RequiresWriteTransaction"/>
    /// runs in a phase that judges rows together, its read of <see cref="Connection"/> or
    /// <see cref="Transaction"/>, or a missing <see cref="Dialect"/>, counts as one of a stored
    /// row (<see cref="NoteStoredRowRead"/>).
    /// The engine's own transformers are known to need no such watch.
    /// </summary>
    internal void WatchReadsOf(IMutationTransformer? transformer, IDbTable table)
        => _readIsUndeclared = transformer is not null && _storedRowRead is not null
            && transformer.GetType().Assembly != typeof(IMutationTransformer).Assembly
            && !transformer.RequiresWriteTransaction(table);

    /// <summary>
    /// Whether an answer of this phase may differ once the batch's earlier rows are written
    /// (<see cref="NoteStoredRowRead"/>): the rows must then be judged and written one by one.
    /// </summary>
    internal bool StoredRowRead => _storedRowRead is { Value: true };

    /// <summary>Whether <see cref="RememberReference"/> recorded this row in the current phase.</summary>
    internal bool ReferenceVerified(IDbTable parent, IReadOnlyDictionary<string, object?> key)
        => _verifiedReferences is { } verified && ReferenceIdentity(parent, key) is { } identity && verified.Contains(identity);

    /// <summary>
    /// Records a parent row the caller has read under the reference lock and accepted. A refusal
    /// is never recorded.
    /// </summary>
    internal void RememberReference(IDbTable parent, IReadOnlyDictionary<string, object?> key)
    {
        if (_verifiedReferences is not { } verified)
            return;
        if (ReferenceIdentity(parent, key) is not { } identity || verified.Add(identity))
            _acceptedReferences!.Add((parent, key));
    }

    /// <summary>
    /// The row's identity as text that no two keys share: each value with its type and length, for
    /// the types whose invariant text is exact. Null for any other type, which is then read every
    /// time.
    /// </summary>
    private static string? ReferenceIdentity(IDbTable parent, IReadOnlyDictionary<string, object?> key)
    {
        var text = new System.Text.StringBuilder();
        void Append(string part) => text.Append(part.Length).Append(':').Append(part);
        Append(parent.TableSchema);
        Append(parent.DbName);
        foreach (var column in key.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (key[column] is not (string or int or long or short or byte or decimal or Guid))
                return null;
            var value = key[column]!;
            Append(column.ToUpperInvariant());
            Append(value.GetType().Name);
            Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!);
        }
        return text.ToString();
    }

    /// <summary>
    /// Module argument values captured from the GraphQL request (e.g.
    /// <c>_hardDelete</c>), keyed by the module's context key. See
    /// <see cref="ModuleApiRegistry.CaptureMutationArguments"/>.
    /// </summary>
    public IReadOnlyDictionary<string, object?> ModuleArguments { get; init; } = ModuleApiRegistry.EmptyArguments;

    /// <summary>Set only by the deferred undo pipeline path to restore a soft-deleted row.</summary>
    public bool RestoreSoftDeleted { get; init; }

    /// <summary>Set only by the deferred undo pipeline path to reinsert a hard-deleted row.</summary>
    public bool RestoreHardDeleted { get; init; }

    /// <summary>
    /// True when this write carries a caller operation id and runs inside the scope that
    /// records it. Internal so only the engine can set it: a table declaring
    /// <c>operation-id: required</c> refuses every chain run without it
    /// (<see cref="OperationId.OperationIdConfig.EnsureCarriesIdWhenRequired"/>).
    /// </summary>
    internal bool RecordsOperationId { get; init; }

    /// <summary>
    /// The server operation whose write this is: set on every write a
    /// <see cref="Operations.BifrostOperationContext"/> makes, null on a generated write,
    /// including a sibling mutation field of the same request. A rule that holds for a
    /// client and not for the host's own operation (a column only an operation may set)
    /// reads it. Only the engine sets it, so a client cannot claim an operation's write.
    /// </summary>
    public Operations.IBifrostOperation? Operation { get; internal init; }

    /// <summary>
    /// The action the caller asked for, set by the wrap for each chain run. It stays
    /// <see cref="MutationType.Delete"/> for a soft delete, which the transformers after
    /// <see cref="SoftDeleteMutationTransformer"/> otherwise see as an update.
    /// </summary>
    internal MutationType? RequestedAction { get; set; }

    /// <summary>
    /// A condition the stored row must meet before any transformer is asked: for a row nested in a
    /// save or sync, that it hangs under the parent it is nested in. The wrap starts the write's
    /// filter from it, so the statement carries it and every stored-row check reads under it. A row
    /// of another parent then answers like one that does not exist. For a clear of
    /// <c>clear-columns</c>, that the row is still due. Null on every other write.
    /// </summary>
    internal TableFilter? RequiredScope { get; init; }

    /// <summary>
    /// True for a chain run whose only result is the filter that says which rows the caller may write
    /// (<see cref="Resolvers.MutationCommandExecutor.RowScopeAsync"/>). It carries the key alone, so a
    /// transformer that refuses a write for a value it lacks stands aside, or its refusal would end
    /// the chain before the later filters (soft delete) are on.
    /// </summary>
    internal bool ReadsRowScopeOnly { get; private set; }

    /// <summary>
    /// True for a <see cref="ReadsRowScopeOnly"/> run ahead of the row's own write: the application
    /// band stands aside, since a host's transformer may act outside the database and runs once for
    /// each row. The row's own statement still carries its filter.
    /// </summary>
    internal bool SkipsApplicationBand { get; private set; }

    /// <summary>This context, for a run that only asks for the row scope.</summary>
    internal MutationTransformContext ForRowScope(bool skipApplicationBand = false)
    {
        var copy = With();
        copy.ReadsRowScopeOnly = true;
        copy.SkipsApplicationBand = skipApplicationBand;
        return copy;
    }

    /// <summary>
    /// The filter the earlier transformers of this chain run put on the write (row scope, soft
    /// delete, concurrency token), set by the wrap before each. A transformer whose answer depends
    /// on the stored row reads it under this, so it judges the row the way the caller sees it.
    /// </summary>
    internal TableFilter? PriorScope { get; set; }

    /// <summary>
    /// This write's per-action bag: the same instance both of its hook phases receive as
    /// <see cref="MutationObserverContext.MutationState"/>, so a transformer that loaded and
    /// locked the row (<see cref="LoadRowForUpdateAsync"/>) hands it to the after-write hook
    /// instead of the hook reading it again. Fresh per write and never shared with the next
    /// action of a batch or request; an operation can start it with entries of its own. A
    /// context built outside a write path gets an empty bag no hook will see.
    /// </summary>
    public IDictionary<string, object?> MutationState { get; internal init; } = MutationObserverContext.NewMutationState();
}

/// <summary>
/// Composite wrapper for multiple mutation transformers.
///
/// <para>The wrap owns the mutation payload's NAME SPACE: it rekeys the incoming
/// data from GraphQL field names to database column names ONCE, before the first
/// transformer runs, and every transformer therefore sees database column names
/// only (see <see cref="MutationTransformersWrap.TransformAsync"/>). Callers must
/// route transformer application through this seam rather than invoking
/// transformers directly, or a renamed column reaches them under a name none of
/// their metadata (write-deny lists, state column, audit columns, enum column map)
/// is expressed in.</para>
/// </summary>
public interface IMutationTransformers : IReadOnlyCollection<IMutationTransformer>
{
    ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context);
}

public sealed class MutationTransformersWrap : IMutationTransformers
{
    private readonly IReadOnlyCollection<IMutationTransformer> _transformers = Array.Empty<IMutationTransformer>();

    /// <summary>The transformers in the priority order they run, sorted once when set.</summary>
    public IReadOnlyCollection<IMutationTransformer> Transformers
    {
        get => _transformers;
        init => _transformers = value.OrderBy(t => t.Priority).ToArray();
    }

    public int Count => Transformers.Count;

    public ValueTask<MutationTransformResult> TransformAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
        => Observers.EngineWriteMeasurement.Current is null
            ? RunChainAsync(table, mutationType, data, context)
            : TimedChainAsync(table, mutationType, data, context);

    private async ValueTask<MutationTransformResult> TimedChainAsync(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
    {
        var start = Observers.EngineWriteMeasurement.Timestamp();
        var result = await RunChainAsync(table, mutationType, data, context);
        Observers.EngineWriteMeasurement.AddTransformerTime(start);
        return result;
    }

    private async ValueTask<MutationTransformResult> RunChainAsync(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context)
    {
        // Every write path runs this seam before it writes, so this is where a table that
        // requires an operation id refuses a write that carries none.
        OperationId.OperationIdConfig.EnsureCarriesIdWhenRequired(table, context.RecordsOperationId);
        var currentType = mutationType;
        // Rekey GraphQL field names to real database column names ONCE, before any
        // transformer runs. Client input is keyed by GraphQL field name, which can be
        // sanitized or prefixed and so differ from the column ("sale-price" surfaces
        // as "sale_price"); transformer configuration — policy write-deny lists, the
        // state-machine state column, audit populate columns, the enum column map — is
        // expressed in database column names. Splitting the two name spaces let a
        // renamed column slip past the write-deny check and skip state-transition
        // validation entirely. One rekey here means every transformer, and the SQL
        // built from its output, shares one name space; keys that are already column
        // names (tenant, soft-delete, audit) pass through untouched.
        var currentData = Resolvers.DbParameterBinder.ToDbColumnKeys(table, data);
        // The configuration chose the columns a clear empties, so no rule about what a caller may
        // write there, and no rewrite of a caller's value, applies to them. Every rule about the row does.
        var clear = Retention.FieldClear.Of(context.MutationState);
        clear?.Withhold(currentData);
        Approval.ApprovalInterceptMutationHook.NoteSentColumns(table, context, currentData.Keys);
        // A pointer the server made becomes its text here; one the caller sent is judged below.
        var callerPointers = Storage.FilePointerGuard.TakeCallerPointers(table, mutationType, currentData);
        // Binary columns arrive as base64 text (the form reads emit); bind their bytes.
        BinaryInputDecoder.Decode(table, currentData, context.Model.TypeMapper);
        // A NaN or infinity arrives as the string every JSON door spells it with; bind the double.
        NonFiniteInputDecoder.Decode(table, currentData);
        var errors = Array.Empty<string>();
        // The classification of the transformer that refused the write: the chain stops at
        // the first one (priority order, so the security band — policy/tenant — is seen
        // first), so a later codeless validation error can never recolor a denial. Only an
        // access-denial condition carries a code; a validation/enum/concurrency error leaves
        // it null → generic fault.
        string? errorCode = null;
        var declaredRefusal = false;
        var refusesValue = false;
        var combinedFilter = context.RequiredScope;
        StateTransitionInfo? stateTransition = null;
        var conflictOnNoRows = false;
        WriteScopeGuard.InsertedRowCheck? insertedRowCheck = null;
        SelfDenyRule? selfDeny = null;
        var nothingToSet = false;

        // An engine's own write that no caller makes: the rules below that judge the caller stand aside.
        var hasCaller = !CallerRuleExemption.IsHeldBy(context.MutationState);

        // A link object (link-read) is closed to a write its own policy lines do not open, whatever
        // chain the host composed: the read twin is decided in LinkRead.TryScope at the read funnel.
        // A chain that carries the policy transformer judges it there, with the same function.
        if (hasCaller && Auth.LinkRead.ColumnFor(table) is not null && !_transformers.Any(t => t is PolicyMutationTransformer)
            && PolicyMutationTransformer.Refuse(table, context.Model.TypeMapper, currentType, currentData, context.UserContext, context.MutationState) is { } linkRefusal)
            return linkRefusal;

        context.RequestedAction = mutationType;
        foreach (var transformer in _transformers)
        {
            if (context.SkipsApplicationBand && transformer.Priority >= BifrostProfile.ApplicationPriorityFloor)
                break;
            if (!hasCaller && CallerRuleExemption.Lifts(transformer))
                continue;
            MutationTransformResult result;
            context.WatchReadsOf(transformer, table);
            try
            {
                if (!transformer.AppliesTo(table, currentType, context))
                    continue;

                context.PriorScope = combinedFilter;
                result = await transformer.TransformAsync(table, currentType, currentData, context);
            }
            finally
            {
                context.WatchReadsOf(null, table);
            }

            if (result.Errors.Length > 0)
            {
                // The write is refused: stop here. The transformers after this one would only
                // add round trips and row locks (the state-machine and tenant-FK checks read the
                // row FOR UPDATE) to a request that is already failing.
                errors = result.Errors;
                errorCode = result.ErrorCode;
                declaredRefusal = result.DeclaredRefusal;
                refusesValue = result.RefusesValue;
                break;
            }

            currentType = result.MutationType;
            currentData = result.Data;

            if (result.AdditionalFilter != null)
            {
                combinedFilter = combinedFilter == null
                    ? result.AdditionalFilter
                    : CombineFilters(combinedFilter, result.AdditionalFilter);
            }

            stateTransition ??= result.StateTransition;
            conflictOnNoRows |= result.ConflictOnNoRows;
            selfDeny ??= result.SelfDeny;
            nothingToSet |= result.NothingToSet;
        }
        if (clear is not null)
        {
            clear.Apply(currentData);
            nothingToSet = false;
            // No caller waits for an answer: a row that moved since the read is the next pass's.
            conflictOnNoRows = false;
        }

        // A workflow transition's write lands only while the row still holds the state the step
        // read; zero rows is a conflict. Applied here, not as a registered transformer, so no host
        // transformer list can drop it.
        if (currentType == MutationType.Update
            && Workflows.WorkflowTransitionGuard.For(context.UserContext, table, currentData) is { } guard)
        {
            var stateFilter = TableFilterFactory.Equals(table, guard.StateColumn, guard.FromState);
            combinedFilter = combinedFilter == null ? stateFilter : CombineFilters(combinedFilter, stateFilter);
            conflictOnNoRows = true;
        }

        // policy-self-deny: judged after the chain, under every filter the chain put on the
        // update, so the caller's own row is refused ACCESS_DENIED while a row the caller cannot
        // see stays the zero-row no-op. Before the write scope, whose probe then reads the row
        // under "not the caller's own row" too.
        if (errors.Length == 0 && currentType == MutationType.Update && selfDeny is not null)
        {
            var outcome = await SelfDenyGuard.EvaluateAsync(table, selfDeny, currentData, combinedFilter, context);
            if (outcome.Denied)
            {
                errors = new[] { SelfDeny.DeniedMessage };
                errorCode = Resolvers.BifrostExecutionError.AccessDeniedCode;
            }
            else
            {
                combinedFilter = combinedFilter == null ? outcome.Filter : CombineFilters(combinedFilter, outcome.Filter);
            }
        }

        // policy-self-deny on insert: judged after the statement, on the row as stored, so a self
        // column the engine, a default or a trigger fills counts like one the client sent.
        SelfDenyGuard.InsertCheck? selfDenyInsertCheck = null;
        if (errors.Length == 0 && currentType == MutationType.Insert)
            selfDenyInsertCheck = SelfDenyGuard.InsertCheck.For(table, currentData, context);

        // policy-write-scope: judged last, against the data the chain settled on and under the
        // scope every transformer put on the write (so a row another transformer hides reads as
        // no row), and here rather than as a registered transformer so no host list drops it.
        // A refusal by an earlier transformer is re-judged when it is not already an access
        // denial: a state-machine refusal of a row the caller may not write at all (the scoped
        // state load found nothing) answers ACCESS_DENIED like every other out-of-scope write.
        if (hasCaller && WriteScope.Binds(table, context.UserContext)
            && (errors.Length == 0
                || (errorCode != Resolvers.BifrostExecutionError.AccessDeniedCode && mutationType != MutationType.Insert)))
        {
            var outcome = await WriteScopeGuard.EvaluateAsync(table, mutationType, currentData, combinedFilter, context);
            if (outcome.Denied)
            {
                errors = new[] { WriteScope.RefusalFor(table, WriteScope.DeniedMessage) };
                errorCode = Resolvers.BifrostExecutionError.AccessDeniedCode;
            }
            else if (errors.Length == 0)
            {
                if (outcome.Filter is not null)
                    combinedFilter = combinedFilter == null ? outcome.Filter : CombineFilters(combinedFilter, outcome.Filter);
                insertedRowCheck = outcome.InsertCheck;
            }
        }

        // policy-write-when: a rule of the stored row, not of the caller, so nobody bypasses it.
        // Judged after every scope is on the write, so a row the caller cannot reach stays the
        // zero-row no-op; by the action the caller asked for, so a soft delete is a delete.
        if (errors.Length == 0 && WriteWhen.For(context.Model, table) is { } writeWhen && writeWhen.Judges(mutationType))
        {
            var outcome = await WriteWhenGuard.EvaluateAsync(
                table, writeWhen, currentData, mutationType == MutationType.Delete && data.Count > 0, combinedFilter, context);
            if (outcome.Refusal is { } refused)
            {
                errors = new[] { refused.Message };
                errorCode = refused.Code;
                declaredRefusal = refused.Declared;
            }
            else if (outcome.Filter is not null)
            {
                combinedFilter = combinedFilter == null ? outcome.Filter : CombineFilters(combinedFilter, outcome.Filter);
            }
        }

        // A file column takes no reference the caller chose. Judged last, so a write the caller may
        // not make at all answers its own denial, and under every scope put on it; here rather than
        // as a registered transformer so no host list drops it.
        if (errors.Length == 0 && callerPointers is not null
            && await Storage.FilePointerGuard.JudgeAsync(
                table, mutationType, callerPointers, currentData, combinedFilter, conflictOnNoRows, context) is { } refusal)
        {
            errors = new[] { refusal.Message };
            errorCode = refusal.Code;
        }

        // Last of all: an upsert or a tree node answers this one as a no-op, so it may not stand
        // in front of a refusal. A stale concurrency token is one, and no statement will judge it.
        if (errors.Length == 0 && nothingToSet)
        {
            var stale = conflictOnNoRows && !await IsStoredVersionAsync(table, currentData, combinedFilter, context);
            errors = new[]
            {
                stale
                    ? Resolvers.MutationCommandExecutor.ConcurrencyConflictMessage
                    : Resolvers.MutationArgumentBinder.NoUpdateColumnsMessage,
            };
            errorCode = stale ? Resolvers.BifrostExecutionError.ConflictCode : Resolvers.MutationArgumentBinder.NoUpdateColumnsCode;
        }

        return new MutationTransformResult
        {
            MutationType = currentType,
            Data = currentData,
            Errors = errors,
            ErrorCode = errorCode,
            AdditionalFilter = combinedFilter,
            StateTransition = stateTransition,
            ConflictOnNoRows = conflictOnNoRows,
            InsertedRowCheck = insertedRowCheck,
            SelfDeny = selfDeny,
            SelfDenyInsertCheck = selfDenyInsertCheck,
            DeclaredRefusal = declaredRefusal,
            // A later judge that replaced the refusal with a denial takes the value refusal with it.
            RefusesValue = refusesValue && errorCode != Resolvers.BifrostExecutionError.AccessDeniedCode,
        };
    }

    /// <summary>
    /// Whether the row a token-guarded update names is there under the filter the chain put on the
    /// write, the token's included: what the update's own row count would have said. The row stays
    /// locked. True without a whole key or a connection, where there is no such row to ask about.
    /// </summary>
    private static async Task<bool> IsStoredVersionAsync(
        IDbTable table, Dictionary<string, object?> data, TableFilter? filter, MutationTransformContext context)
    {
        var keyData = Resolvers.MutationArgumentBinder.SplitKeyAndSet(table, data).keyData;
        if (context.Connection is null || context.Dialect is null
            || keyData.Count == 0 || !Resolvers.MutationArgumentBinder.IsCompleteOrAbsentKey(table, keyData.Keys))
            return true;
        var (whereSuffix, parameters) = Resolvers.MutationCommandExecutor.RenderAdditionalFilter(filter, context.Dialect);
        return await Resolvers.MutationCommandExecutor.UpdateTargetExistsAsync(
            context.Connection, context.Transaction, context.Dialect, table, keyData, whereSuffix, parameters, context.CancellationToken);
    }

    private static TableFilter CombineFilters(TableFilter existing, TableFilter additional) =>
        TableFilter.CombineAnd(existing, additional);

    public IEnumerator<IMutationTransformer> GetEnumerator() => Transformers.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
