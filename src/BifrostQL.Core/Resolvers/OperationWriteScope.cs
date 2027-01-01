using System.Data.Common;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// One connection and one transaction shared by every read and write a mutation
    /// operation makes (see <c>BifrostQL.Core.Operations.IBifrostOperation</c>). It is opened by
    /// <see cref="MutationCommandExecutor.RunInTransactionAsync(IDbConnFactory, Func{DbConnection, DbTransaction, Task}, CancellationToken)"/>,
    /// the same open/commit/rollback/error-mapping a generated mutation uses, so an operation
    /// commits as a unit or rolls back as a unit and its database errors reach the wire exactly
    /// as a generated write's do.
    ///
    /// <para>A pipeline write joins the scope instead of opening its own transaction
    /// (<see cref="MutationPipelineContext.WriteScope"/>), and an intent read runs on the
    /// scope's connection, so the operation reads its own uncommitted writes and never blocks
    /// on its own locks from a second connection. Post-commit notifications (mutation and
    /// state-transition observers) are queued with <see cref="AfterCommit"/> and run only once
    /// the scope has committed, so no observer sees a write that is later rolled back.</para>
    ///
    /// <para>A failed statement, read or write, and a refused write mark the scope faulted. The
    /// operation's code may catch the exception, but the scope refuses every later statement and
    /// refuses to commit, on every engine: Postgres has already aborted the transaction and would
    /// answer COMMIT with a silent rollback, the others would commit half an operation, and a
    /// half-applied operation is exactly what the scope exists to prevent. Two answers that are
    /// not failures leave it usable: no row to lock, and a read refused before it ran.</para>
    ///
    /// <para>A scope may also travel in a user context under <see cref="ContextKey"/>, which is how
    /// a workflow transaction (<c>Workflows.IWorkflowTransaction</c>) puts each of its GraphQL
    /// documents on one transaction: the generated insert, update and delete fields and the
    /// generated reads join the scope <see cref="Ambient"/> finds. The type is internal and has no
    /// public constructor, so no claim or wire value can stand in for one.</para>
    /// </summary>
    internal sealed class OperationWriteScope
    {
        /// <summary>The user-context key an ambient scope travels under.</summary>
        public const string ContextKey = "_bifrost_write_scope";

        private readonly List<Func<Task>> _afterCommit = new();
        private Exception? _firstFault;
        private bool _ended;

        private OperationWriteScope(DbConnection connection, DbTransaction transaction)
        {
            Connection = connection;
            Transaction = transaction;
        }

        /// <summary>
        /// The scope <paramref name="userContext"/> carries, or null when it carries none or that
        /// scope has ended. Post-commit observers run with the write's user context after the
        /// commit, and what they write is a write of its own.
        /// </summary>
        public static OperationWriteScope? Ambient(IDictionary<string, object?> userContext)
            => userContext.TryGetValue(ContextKey, out var value) && value is OperationWriteScope { _ended: false } scope
                ? scope
                : null;

        public DbConnection Connection { get; }

        public DbTransaction Transaction { get; }

        /// <summary>
        /// The per-transaction hook bag (<c>MutationObserverContext.TransactionState</c>) every
        /// write in the scope shares, as a batch and a tree sync share theirs: one operation is one
        /// transaction, so it holds one deferred change set, not one per write.
        /// </summary>
        public IDictionary<string, object?> TransactionState { get; } = Modules.MutationObserverContext.NewMutationState();

        /// <summary>Queues a post-commit notification; it runs only if the scope commits.</summary>
        public void AfterCommit(Func<Task> notification) => _afterCommit.Add(notification);

        /// <summary>
        /// Runs <paramref name="body"/> inside a new scope, commits, then runs the queued
        /// post-commit notifications in order.
        /// </summary>
        public static async Task<T> RunAsync<T>(
            IDbConnFactory connFactory, Func<OperationWriteScope, Task<T>> body, CancellationToken cancellationToken)
        {
            OperationWriteScope? scope = null;
            T result = default!;
            await MutationCommandExecutor.RunInTransactionAsync(connFactory, async (connection, transaction) =>
            {
                scope = new OperationWriteScope(connection, transaction);
                try
                {
                    result = await body(scope);
                }
                catch (Exception ex) when (ex is not (BifrostExecutionError or OperationCanceledException or DbException))
                {
                    // A statement already failed and the code threw something else after catching
                    // it: the first failure still names the operation's error.
                    if (scope._firstFault is not null)
                        throw scope.Refusal("A statement inside the operation failed, so the operation was rolled back.");
                    // The operation's own code threw (bad input, a bug): not a database error, so
                    // it must not reach the catch-all that reports DATABASE_ERROR. The text is
                    // the app's, not curated for the wire, so it stays the inner exception.
                    throw new BifrostExecutionError("The operation failed, so it was rolled back.", ex)
                    {
                        ErrorCode = Operations.BifrostOperationContext.OperationFailedCode,
                    };
                }
                finally
                {
                    scope._ended = true;
                }
                if (scope._firstFault is not null)
                    throw scope.Refusal("A statement inside the operation failed, so the operation was rolled back.");
            }, cancellationToken);

            foreach (var notification in scope!._afterCommit)
                await notification();
            return result;
        }

        /// <summary>
        /// Runs one pipeline write on the scope's connection and transaction. Commit and
        /// rollback belong to <see cref="RunAsync{T}"/>; this only records a failure.
        /// </summary>
        public async Task JoinAsync(Func<DbConnection, DbTransaction, Task> work)
        {
            ThrowIfFaulted();
            try
            {
                await work(Connection, Transaction);
            }
            catch (Exception ex) when (ex is BifrostExecutionError or OperationCanceledException)
            {
                MarkFaulted(ex);
                throw;
            }
            catch (Exception ex)
            {
                // The same mapping a standalone write applies in RunInTransactionAsync.
                var error = BifrostExecutionError.FromDatabaseException(ex);
                MarkFaulted(error);
                throw error;
            }
        }

        // Marks the refusal in Exception.Data, so its type stays the one every other failure has.
        private static readonly object TurnedAwayKey = new();

        /// <summary>Refuses a statement once an earlier one in the scope has failed.</summary>
        public void ThrowIfFaulted()
        {
            if (_firstFault is null)
                return;
            var refusal = Refusal("A previous statement inside the operation failed; no further statements run in it.");
            refusal.Data[TurnedAwayKey] = true;
            throw refusal;
        }

        /// <summary>
        /// Whether <paramref name="error"/> is <see cref="ThrowIfFaulted"/>'s refusal: the statement never
        /// ran. A workflow's trace uses it to tell the step that failed from the ones turned away after it.
        /// </summary>
        public static bool WasTurnedAway(Exception error) => error.Data.Contains(TurnedAwayKey);

        /// <summary>Records a failed statement; only the first failure names the operation's error.</summary>
        public void MarkFaulted(Exception fault) => _firstFault ??= fault;

        private BifrostExecutionError Refusal(string message) =>
            new(message, _firstFault!) { ErrorCode = (_firstFault as BifrostExecutionError)?.ErrorCode };
    }
}
