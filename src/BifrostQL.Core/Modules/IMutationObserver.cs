using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BifrostQL.Core.Modules;

public interface IMutationObserver
{
    ValueTask OnMutationAsync(MutationObserverContext context);
}

public sealed record MutationObserverContext
{
    public required IDbTable Table { get; init; }
    public required MutationType MutationType { get; init; }
    public required IDictionary<string, object?> Data { get; init; }
    public required object? Result { get; init; }

    /// <summary>
    /// The rows the write changed, set by the pipeline that ran it: 1 for an insert, the
    /// database's count for an update or delete. Null in the before-commit phase (nothing has
    /// run yet) and for a notification that is not one counted write (a tree save). A hook
    /// or observer gates on this, never on <see cref="Result"/>: on an insert Result is the
    /// generated key, which can be 0.
    /// </summary>
    public int? AffectedRows { get; init; }
    public required IDictionary<string, object?> UserContext { get; init; }

    /// <summary>
    /// The request's abort signal. The in-transaction phases pass it to every command they run,
    /// so a client that gives up does not leave a hook's read waiting on a row lock (and the
    /// connection and transaction held) until the lock frees or the command times out.
    /// </summary>
    public CancellationToken CancellationToken { get; init; }

    // --- Before-commit-only ambient state ---
    // These are populated ONLY during the before-commit phase (by
    // MutationNotifier.RunBeforeCommitHooksAsync), where a hook may need to write
    // into the SAME transaction as the data change — the transactional-outbox /
    // domain-event pattern. In the post-commit observer phase the transaction has
    // already committed and these are all null, exactly like Result is null in the
    // before-commit phase. A before-commit hook that writes SQL must execute it on
    // Connection/Transaction so its write commits or rolls back atomically with the
    // mutation.

    /// <summary>The open connection for the in-flight mutation (before-commit only; else null).</summary>
    public DbConnection? Connection { get; init; }

    /// <summary>
    /// The open transaction wrapping the mutation (before-commit only; else null). Also
    /// null on the TreeSync path, which drives its transaction with SQL BEGIN/COMMIT on
    /// the connection rather than through a DbTransaction object; a hook's own command
    /// then runs on that same ambient transaction. The connection's presence — not the
    /// transaction object's — is what tells a hook it is in-transaction.
    /// </summary>
    public DbTransaction? Transaction { get; init; }

    /// <summary>The database model, for reading model-level metadata (before-commit only; else null).</summary>
    public IDbModel? Model { get; init; }

    /// <summary>The SQL dialect for the in-flight mutation's connection (before-commit only; else null).</summary>
    public ISqlDialect? Dialect { get; init; }

    /// <summary>
    /// The connection factory for the in-flight mutation (before-commit only; else null). A
    /// before-commit hook that must DURABLY write while ABORTING the mutation — the approval
    /// intercept, which enqueues a pending_changes row and then vetoes the target write — needs
    /// its own connection/transaction: the veto surfaces as a <c>BifrostExecutionError</c> that
    /// rolls the mutation's transaction back, so a write on <see cref="Connection"/>/
    /// <see cref="Transaction"/> would be discarded with it. Writing on a fresh connection from
    /// this factory lets the enqueue commit independently of the vetoed target write. A hook
    /// that only reads the pre-image (change-history) uses <see cref="Connection"/> and ignores
    /// this. Populated on every before-commit path (single-row, batch, TreeSync).
    /// </summary>
    public IDbConnFactory? ConnFactory { get; init; }

    /// <summary>
    /// Scratchpad shared by the before-commit and after-write in-transaction phases of
    /// the SAME mutation, so a hook that must observe the row BEFORE the write (the
    /// change-history before-image) can hand that observation to its own after-write
    /// phase, where the result — and thus whether the write actually changed anything —
    /// is finally known. The caller creates one per mutation and passes it to both
    /// phases; a write path that runs only one phase leaves the other's entry absent,
    /// which every reader must treat as "not captured" and fail closed on rather than
    /// as an empty before-image. Required — no silent default — so the compiler forces
    /// every write path to decide which bag a mutation's two phases share. Scoped per
    /// ACTION even inside a multi-action transaction (a batch, a TreeSync): state that must
    /// outlive one action belongs in <see cref="TransactionState"/>.
    /// </summary>
    public required IDictionary<string, object?> MutationState { get; init; }

    /// <summary>
    /// Scratchpad shared by every action of the SAME write transaction — a batch's rows, a
    /// TreeSync's nodes, or the single row of a single-row write. This is the ONLY correct
    /// home for state whose lifetime is the transaction rather than the action: the deferred
    /// module's held change set, which every mutation of one transaction must attach its
    /// delta to. Per-ACTION state (the history before-image, the approval divert signal and
    /// logical verb) belongs in <see cref="MutationState"/> instead; keeping it here would
    /// carry one action's decision into the next one's write. Defaults to a fresh bag, which
    /// is exactly right for a write path whose transaction holds one action — a multi-action
    /// path passes its own bag explicitly.
    /// </summary>
    public IDictionary<string, object?> TransactionState { get; init; } = NewMutationState();

    /// <summary>
    /// One scratchpad per mutation, shared by that mutation's before-commit and
    /// after-write in-transaction hook phases (see <see cref="MutationState"/>). Scoped
    /// per mutation — never per request, batch, or tree — so one row's before-image can
    /// never be paired with the next row's write. Ordinal keys: state keys are exact,
    /// code-owned strings. Also builds the per-transaction bag
    /// (<see cref="TransactionState"/>), which has the same shape but a wider lifetime.
    /// </summary>
    public static Dictionary<string, object?> NewMutationState() => new(StringComparer.Ordinal);
}

// A before-commit veto hook. Unlike IMutationObserver (which fires AFTER the
// write and cannot abort), this runs immediately BEFORE the single-statement
// write in DbTableMutateResolver. Returning a non-empty error list — or
// throwing — aborts the mutation so the write never happens. Use for
// outbox/domain-event/veto patterns where post-commit metrics are insufficient.
//
// NOTE on the context: BeforeCommitAsync reuses MutationObserverContext for a
// uniform shape, but the write has NOT happened yet, so context.Result is
// always null in this phase. Do not depend on Result here.
public interface IBeforeCommitMutationHook
{
    ValueTask<IReadOnlyList<string>> BeforeCommitAsync(MutationObserverContext context);

    /// <summary>
    /// Whether this hook acts on <paramref name="table"/> at all. It is the one answer every
    /// write path reads: the composite calls the hook only for a table this accepts, and the
    /// set-based fast paths (filtered update, bulk batch) keep the per-row path only when some
    /// hook accepts the table. Every built-in hook no-ops for a table without its own
    /// metadata, and the built-ins are registered UNCONDITIONALLY, so "is a hook registered?"
    /// is true in every host and would kill both fast paths everywhere (finding H5).
    ///
    /// FAIL CLOSED: the default is true. A hook that cannot decide from the table's
    /// metadata — any hook that does not override this — is called for every table and keeps
    /// the per-row path for every table. A hook that overrides it is never called for a table
    /// it refuses, on any path, so its body need not repeat the check.
    /// </summary>
    bool AppliesTo(IDbTable table) => true;
}

// Composite for before-commit hooks. Parallel to MutationObservers, but with the
// OPPOSITE failure contract: it does NOT swallow. Hooks run in registration
// order; their returned errors are aggregated, and a thrown exception
// propagates. The resolver turns a non-empty aggregate (or a propagated throw)
// into an aborted mutation before any SQL executes.
public sealed class BeforeCommitMutationHooks
{
    private readonly IReadOnlyCollection<IBeforeCommitMutationHook> _hooks;

    // What the questions below are asked of. The cascade hook acts on a purge alone, which deletes row by row,
    // so it keeps no other write from sharing statements.
    private IEnumerable<IBeforeCommitMutationHook> WriteHooks => _hooks.Where(hook => hook is not Retention.CascadeErasureHook);

    public BeforeCommitMutationHooks(IReadOnlyCollection<IBeforeCommitMutationHook> hooks)
    {
        _hooks = hooks;
    }

    /// <summary>
    /// True when at least one registered hook can act on <paramref name="table"/> — the
    /// question the set-based fast paths ask. Registration alone answers nothing: the
    /// built-ins are always registered and no-op per table.
    /// </summary>
    public bool AnyApplies(IDbTable table)
    {
        foreach (var hook in WriteHooks)
            if (hook.AppliesTo(table))
                return true;
        return false;
    }

    /// <summary>
    /// True when a hook other than the change-history writer can act on <paramref name="table"/>.
    /// That one does nothing before an insert; any other may read what the earlier rows wrote.
    /// </summary>
    internal bool AnyAppliesBesideHistory(IDbTable table)
        => WriteHooks.Any(hook => hook is not History.HistoryMutationHook && hook.AppliesTo(table));

    // Runs, in order, every hook that applies to the context's table and aggregates
    // returned errors. Exceptions are NOT caught — a throwing hook aborts the mutation
    // just as returned errors do. Returns an empty list when all hooks pass (the write
    // may proceed).
    public async ValueTask<IReadOnlyList<string>> RunAsync(MutationObserverContext context)
    {
        List<string>? errors = null;
        foreach (var hook in _hooks)
        {
            if (!hook.AppliesTo(context.Table))
                continue;
            var hookErrors = await hook.BeforeCommitAsync(context);
            if (hookErrors is { Count: > 0 })
                (errors ??= new List<string>()).AddRange(hookErrors);
        }
        return (IReadOnlyList<string>?)errors ?? Array.Empty<string>();
    }
}

// An after-write, in-transaction hook. Unlike IBeforeCommitMutationHook (which
// runs BEFORE the write and cannot see its result) this runs immediately AFTER
// the write but still INSIDE the same transaction, so context.Result carries the
// write outcome — crucially, the database-generated identity on an INSERT. This
// is the correct seam for the transactional outbox / domain-event pattern: the
// event row is written in the same transaction as the data change AND can name
// the generated key. A thrown exception is NOT swallowed — it rolls the whole
// mutation back, so a failure to record the event prevents the data commit.
public interface IInTransactionMutationHook
{
    ValueTask AfterWriteInTransactionAsync(MutationObserverContext context);

    /// <summary>
    /// Whether this hook acts on <paramref name="table"/> at all. Same contract — the
    /// composite calls the hook only for a table this accepts, with the same fail-closed
    /// default of true — as <see cref="IBeforeCommitMutationHook.AppliesTo"/>.
    /// </summary>
    bool AppliesTo(IDbTable table) => true;
}

// Composite for after-write in-transaction hooks. Runs each in registration order
// and does NOT swallow: a throw propagates so the caller's transaction rolls back
// (exactly-once — no event without its data change, no data change without its event).
public sealed class InTransactionMutationHooks
{
    private readonly IReadOnlyCollection<IInTransactionMutationHook> _hooks;

    // What the questions below are asked of. The cascade hook acts on a purge alone, which deletes row by row,
    // so it keeps no other write from sharing statements.
    private IEnumerable<IInTransactionMutationHook> WriteHooks => _hooks.Where(hook => hook is not Retention.CascadeErasureHook);

    public InTransactionMutationHooks(IReadOnlyCollection<IInTransactionMutationHook> hooks)
    {
        _hooks = hooks;
    }

    /// <summary>
    /// True when at least one registered hook can act on <paramref name="table"/> — see
    /// <see cref="BeforeCommitMutationHooks.AnyApplies"/>.
    /// </summary>
    public bool AnyApplies(IDbTable table)
    {
        foreach (var hook in WriteHooks)
            if (hook.AppliesTo(table))
                return true;
        return false;
    }

    /// <summary>
    /// True when a hook that cannot record a run of a table with change history applies to
    /// <paramref name="table"/>: any but the history writer and, where it can, the undo-record writer.
    /// </summary>
    internal bool AnyAppliesBesideRunRecorders(IDbTable table)
        => WriteHooks.Any(hook => hook is not History.HistoryMutationHook && !RecordsUndoOfRuns(hook, table) && hook.AppliesTo(table));

    /// <summary>Whether writes of <paramref name="table"/> leave undo records, taken from a run's history images.</summary>
    internal bool RecordsUndoOfRuns(IDbTable table)
        => RecordsHistory(table) && _hooks.Any(hook => RecordsUndoOfRuns(hook, table));

    private static bool RecordsUndoOfRuns(IInTransactionMutationHook hook, IDbTable table)
        => hook is Deferred.DeferredDeltaMutationHook && hook.AppliesTo(table) && Deferred.DeferredDeltaMutationHook.TakesRuns(table);

    /// <summary>Whether a hook of type <typeparamref name="THook"/> is registered.</summary>
    internal bool Has<THook>() where THook : IInTransactionMutationHook => _hooks.Any(h => h is THook);

    /// <summary>
    /// True when a hook that is not set-aware applies to <paramref name="table"/>: such a hook is
    /// called around each row's own statement, so the table's rows cannot share one statement.
    /// </summary>
    public bool AnyPerRowApplies(IDbTable table)
    {
        foreach (var hook in WriteHooks)
            if (hook is not IInTransactionSetMutationHook && hook.AppliesTo(table))
                return true;
        return false;
    }

    /// <summary>
    /// <see cref="AnyPerRowApplies"/> for a run of inserts: the change-history writer takes one
    /// whole, except where it calls a host's own writer, and so does the undo-record writer beside it.
    /// </summary>
    internal bool AnyPerRowAppliesToInsertRun(IDbModel model, IDbTable table)
        => WriteHooks.Any(hook => hook is not IInTransactionSetMutationHook && hook.AppliesTo(table)
                              && !(RecordsHistory(table) && RecordsUndoOfRuns(hook, table))
                              && !(hook is History.HistoryMutationHook && History.HistoryMutationHook.TakesInsertRuns(model, table)));

    /// <summary>Whether the change-history writer is registered and applies to <paramref name="table"/>.</summary>
    internal bool RecordsHistory(IDbTable table)
        => _hooks.Any(hook => hook is History.HistoryMutationHook && hook.AppliesTo(table));

    /// <summary>A single-row write: every applying hook, a set-aware one with a one-row set.</summary>
    public async ValueTask RunAsync(MutationObserverContext context)
    {
        foreach (var hook in _hooks)
        {
            if (hook.AppliesTo(context.Table))
                await hook.AfterWriteInTransactionAsync(context);
        }
    }

    /// <summary>One row of a write of many rows: the applying hooks that are not set-aware.</summary>
    public async ValueTask RunPerRowAsync(MutationObserverContext context)
    {
        foreach (var hook in _hooks)
        {
            if (hook is not IInTransactionSetMutationHook && hook.AppliesTo(context.Table))
                await hook.AfterWriteInTransactionAsync(context);
        }
    }

    /// <summary>
    /// A write of many rows, once it is written: each applying set-aware hook once with every row
    /// the write changed, in row order. An empty set runs nothing.
    /// </summary>
    public async ValueTask RunSetAwareAsync(MutationSetContext set)
    {
        if (set.Rows.Count == 0)
            return;
        foreach (var hook in _hooks)
        {
            if (hook is IInTransactionSetMutationHook setHook && hook.AppliesTo(set.Table))
                await setHook.AfterSetWriteInTransactionAsync(set);
        }
    }
}

public sealed class MutationObservers
{
    private readonly IReadOnlyCollection<IMutationObserver> _observers;
    private readonly ILogger<MutationObservers> _logger;

    public MutationObservers(
        IReadOnlyCollection<IMutationObserver> observers,
        ILogger<MutationObservers>? logger = null)
    {
        _observers = observers;
        _logger = logger ?? NullLogger<MutationObservers>.Instance;
    }

    // Observers must not abort the caller's mutation — the SQL may already be
    // committed by the time we notify. Per-observer failures are logged and
    // swallowed so one bad observer can't poison the rest. They act for the
    // caller, so they get the context without the engine's marks; taking those
    // out stays inside the try, because it can throw too.
    public async ValueTask NotifyAsync(MutationObserverContext context)
    {
        foreach (var observer in _observers)
        {
            try
            {
                var userContext = EngineWriteMarks.Without(context.UserContext);
                if (!ReferenceEquals(userContext, context.UserContext))
                    context = context with { UserContext = userContext };
                await observer.OnMutationAsync(context);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Mutation observer {Observer} threw on {MutationType} of {Table}.",
                    observer.GetType().FullName,
                    context.MutationType,
                    context.Table.DbName);
            }
        }
    }
}
