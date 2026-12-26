using System.Data.Common;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Resolvers.BulkBatch
{
    /// <summary>The wire operation a staged row applies: the letter that lands in the staging table's op column.</summary>
    public enum BulkOpCode
    {
        Insert,
        Update,
        Delete,
    }

    /// <summary>
    /// One transformer-processed batch action, ready for staging. <see cref="Values"/> is keyed by
    /// REAL DB column names (transformer output already rekeyed via the pipeline) — for an insert
    /// the columns to insert, for an update the SET columns plus the key columns, for a delete the
    /// WHERE columns. <see cref="Seq"/> is the action's position in the original batch (the staging
    /// clustered-index key); <see cref="Group"/> is the run of adjacent rows sharing its op and
    /// column signature, so rows writing different column sets never share a set-based statement.
    /// </summary>
    public sealed record BulkStagedAction(
        int Seq,
        BulkOpCode Op,
        int Group,
        bool ConflictOnNoRows,
        IReadOnlyDictionary<string, object?> Values);

    /// <summary>
    /// One set-based statement to emit: every staged row with this op + group is applied by a
    /// single INSERT…SELECT / UPDATE…JOIN / DELETE…JOIN. Groups apply in order and hold only
    /// adjacent rows, which is what keeps a batch in document order. <see cref="FilterSql"/> is the
    /// transformer chain's rendered additional filter (empty, or a leading <c>" AND (…)"</c>
    /// suffix exactly as <c>MutationCommandExecutor.RenderAdditionalFilter</c> produces it) —
    /// identical for every row in the group, verified by the plan builder; its parameters bind on
    /// the command, never into staging columns. An update of a table with a whole-number
    /// <c>concurrency-token</c> also compares the stored token with the row's staged one
    /// (<c>" AND (t.[version] = s.[__c_version] - 1)"</c>), so a statement must call its target
    /// <c>t</c>, its staging table <c>s</c>, and stage each column under
    /// <see cref="StagedBulkBatchExecutorBase.StagedColumn"/>.
    /// </summary>
    public sealed record BulkOpGroup(
        BulkOpCode Op,
        int Id,
        IReadOnlyList<string> SetColumns,
        IReadOnlyList<string> KeyColumns,
        string FilterSql,
        IReadOnlyList<SqlParameterInfo> FilterParameters)
    {
        /// <summary>
        /// Asks for each affected row's stored version (<see cref="ISqlDialect.StoredRowVersionExpression"/>)
        /// in <see cref="BulkBatchResult.RowVersions"/>: as this statement left the row, or for a
        /// delete as it found it. Set only on a dialect that has one.
        /// </summary>
        public bool ReturnsRowVersion { get; init; }
    }

    /// <summary>
    /// A fully transformed batch, ready for a dialect's set-based execution: load
    /// <see cref="Rows"/> into a staging table cloned from the target, then apply each
    /// <see cref="Groups"/> statement inside ONE inline SQL transaction. Column and table names
    /// are raw DB identifiers from the trusted schema model; the executor escapes them with its
    /// own dialect.
    /// </summary>
    public sealed record BulkBatchPlan(
        string TableSchema,
        string TableDbName,
        IReadOnlyList<string> StagingColumns,
        IReadOnlyList<BulkStagedAction> Rows,
        IReadOnlyList<BulkOpGroup> Groups)
    {
        /// <summary>
        /// Each staging column's type for a parameter bound to it (the column's
        /// <c>ParameterDataType</c>), in <see cref="StagingColumns"/> order, or null when unknown.
        /// The chunked staging load casts each placeholder to it, as the per-row insert does, so
        /// a column PostgreSQL will not assign text to (an enum, a date) loads from a text value.
        /// </summary>
        public IReadOnlyList<string?>? StagingColumnTypes { get; init; }
    }

    /// <summary>
    /// The set-based outcome: <see cref="TotalAffected"/> is the database-reported affected-row
    /// total across every statement (the AffectedRows contract — never inferred), and
    /// <see cref="AffectedSeqs"/> holds one entry per target row an update/delete staged row
    /// affected — a seq repeats when its predicate matched several rows, and a scoped-away row
    /// is absent (inserts always affect exactly one row and are not listed).
    /// </summary>
    /// <param name="StagingLoad">How the staging table was loaded, so a fallback from the
    /// streaming load is visible to logs and tests instead of silent.</param>
    public sealed record BulkBatchResult(int TotalAffected, IReadOnlyList<int> AffectedSeqs, BulkStagingLoad StagingLoad)
    {
        /// <summary>
        /// The stored version of each row in <see cref="AffectedSeqs"/>, in its order, when a group
        /// asked for it (<see cref="BulkOpGroup.ReturnsRowVersion"/>); else null.
        /// </summary>
        public IReadOnlyList<string>? RowVersions { get; init; }
    }

    /// <summary>
    /// How an executor loaded its staging table: streamed through the provider's bulk protocol
    /// (SqlBulkCopy, binary COPY, MySqlBulkCopy), or by the chunked parameterized INSERT, with the
    /// reason the stream was not used. Both load the same rows; the chunked load is slower.
    /// </summary>
    public sealed record BulkStagingLoad(bool Streamed, string? ChunkedReason)
    {
        public static readonly BulkStagingLoad Stream = new(true, null);

        public static BulkStagingLoad Chunked(string reason) => new(false, reason);
    }

    /// <summary>
    /// A dialect's set-based batch capability: stage the plan's rows on the given open
    /// connection and apply them inside one inline SQL transaction
    /// (<c>BEGIN TRANSACTION … COMMIT</c>, rolled back atomically on any failure). A row whose
    /// plan demanded <see cref="BulkStagedAction.ConflictOnNoRows"/> but matched no target row
    /// aborts the whole batch with the pipeline's CONFLICT error. Exposed per conn-factory via
    /// <see cref="Model.IDbConnFactory.BulkBatchExecutor"/>; a factory without one keeps the
    /// per-row batch path.
    /// </summary>
    public interface IBulkBatchExecutor
    {
        Task<BulkBatchResult> ExecuteAsync(BulkBatchPlan plan, DbConnection connection, CancellationToken cancellationToken);

        /// <summary>
        /// Runs the plan on a caller's open connection and transaction (a mutation operation's
        /// scope) instead of an inline transaction of its own: every statement enlists in
        /// <paramref name="transaction"/>, nothing commits or rolls back the transaction, and the
        /// staging tables are dropped before returning. Staging runs under a savepoint; a staging
        /// failure rolls back to it and throws <see cref="BulkBatchStagingException"/>, leaving
        /// the transaction usable for the per-row path. A failure after the target DML begins
        /// propagates, and the caller rolls the transaction back. Returns null when the executor
        /// cannot join a transaction (the default, and a transaction without savepoints); the
        /// caller then runs the batch per row.
        /// </summary>
        Task<BulkBatchResult?> TryExecuteInTransactionAsync(
            BulkBatchPlan plan, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
            => Task.FromResult<BulkBatchResult?>(null);
    }

    /// <summary>Savepoint helpers shared by the executors' in-transaction mode.</summary>
    public static class BulkBatchSavepoint
    {
        /// <summary>The savepoint name staging runs under.</summary>
        public const string Name = "bifrost_bulk_stage";

        /// <summary>
        /// Runs <paramref name="stage"/> under a savepoint, through <see cref="DbTransaction"/>'s
        /// savepoint API (check <see cref="DbTransaction.SupportsSavepoints"/> first).
        /// </summary>
        public static Task<T> StageAsync<T>(
            DbTransaction transaction, string tableRef, Func<Task<T>> stage, Func<Task> cleanup, CancellationToken ct)
            => StageAsync(
                () => transaction.SaveAsync(Name, ct),
                () => transaction.RollbackAsync(Name, CancellationToken.None),
                () => transaction.ReleaseAsync(Name, ct),
                tableRef, stage, cleanup);

        /// <summary>
        /// Runs <paramref name="stage"/> between <paramref name="save"/> and
        /// <paramref name="release"/>. On failure it runs <paramref name="rollback"/> (to the
        /// savepoint), then <paramref name="cleanup"/> (temp-table DDL is not transactional on
        /// every engine), and throws <see cref="BulkBatchStagingException"/>. For a provider whose
        /// transaction exposes savepoints only through its own API (SQL Server's
        /// <c>SqlTransaction.Save</c>).
        /// </summary>
        public static async Task<T> StageAsync<T>(
            Func<Task> save, Func<Task> rollback, Func<Task> release,
            string tableRef, Func<Task<T>> stage, Func<Task> cleanup)
        {
            await save();
            try
            {
                var result = await stage();
                await release();
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                try { await rollback(); }
                catch { /* the per-row path will surface a broken transaction */ }
                try { await cleanup(); }
                catch { /* best effort: the temp tables die with the connection */ }
                // The database ended a deadlock victim's transaction (MySQL and SQL Server roll all of
                // it back), so the per-row path must not carry on over it.
                if (BifrostExecutionError.IsDeadlockVictim(ex) || ex is BulkBatchStagingException)
                    throw;
                throw new BulkBatchStagingException($"Bulk batch staging failed for '{tableRef}'.", ex);
            }
        }
    }

    /// <summary>
    /// Raised by an executor for a failure during the STAGING phase — staging-table DDL or the
    /// bulk load — before the inline transaction touches the target table. Nothing was written
    /// (the staging table dies with the connection), so the pipeline may safely retry the batch
    /// on the per-row path. A failure after the target DML begins must never use this type.
    /// </summary>
    public class BulkBatchStagingException : Exception
    {
        public BulkBatchStagingException(string message, Exception? inner) : base(message, inner) { }
    }
}
