using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Resolvers.BulkBatch
{
    /// <summary>One statement of an op-group's application, in execution order.</summary>
    /// <param name="Sql">The statement text.</param>
    /// <param name="CountsTowardTotal">True for the group's data write (its DB-reported
    /// affected count sums into <see cref="BulkBatchResult.TotalAffected"/>); false for a
    /// helper statement such as MySQL's matched-row probe.</param>
    /// <param name="BindFilter">Whether the group's transformer-filter parameters bind on
    /// this statement's command.</param>
    public readonly record struct StagedStatement(string Sql, bool CountsTowardTotal, bool BindFilter);

    /// <summary>
    /// Provider-agnostic flow for dialects that stage batch rows through a session-scoped
    /// temp table and apply them with set-based DML inside a SQL-level transaction
    /// (<see cref="ISqlDialect.BeginTransactionSql"/> … COMMIT — never the ADO
    /// <see cref="DbTransaction"/> API). Subclasses supply only SQL text; everything here is
    /// plain <see cref="DbConnection"/>/<see cref="DbCommand"/> work:
    ///
    /// 1. STAGING (outside the transaction — a temp table dies with the connection, so a
    ///    failure here has written nothing and throws <see cref="BulkBatchStagingException"/>,
    ///    the pipeline's safe-fallback signal): staging DDL, then chunked multi-row
    ///    parameterized INSERTs — values bind exactly as the per-row path binds them, so the
    ///    engine's parameter coercion rules stay identical. Last, the staged keys are compared as
    ///    the database compares them (<see cref="StagedKeyCollision"/>): two rows for one target row
    ///    also fall back, since a joined write would apply only one of them.
    /// 2. APPLY: BEGIN; per-group statements (each statement its own command on the open
    ///    session transaction, its DB-reported affected count summed when the statement is
    ///    the group's data write); then the conflict probe — any __conflict row absent from
    ///    the out-table means a concurrency-guarded write matched nothing, so ROLLBACK and
    ///    raise the pipeline's CONFLICT error; otherwise COMMIT.
    /// 3. Read the out-table's per-affected-row seq entries back on the same connection.
    ///
    /// SQL Server does not use this base: it ships its own single-command batch with an
    /// in-transaction THROW and SqlBulkCopy staging (<c>SqlServerBulkBatchExecutor</c>).
    /// </summary>
    public abstract class StagedBulkBatchExecutorBase : IBulkBatchExecutor
    {
        public const string SeqColumn = "__seq";
        public const string OpColumn = "__op";
        public const string GroupColumn = "__grp";
        public const string ConflictColumn = "__conflict";
        public const string VersionColumn = "__version";
        public const string StagedColumnPrefix = "__c_";

        /// <summary>Cap on bound parameters per staging INSERT chunk (well under every engine's limit).</summary>
        private const int MaxParametersPerChunk = 500;

        public static string StagedColumn(string column) => StagedColumnPrefix + column;

        public static char OpLetter(BulkOpCode op) => op switch
        {
            BulkOpCode.Insert => 'I',
            BulkOpCode.Update => 'U',
            BulkOpCode.Delete => 'D',
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };

        protected abstract ISqlDialect Dialect { get; }

        /// <summary>Staging DDL statements, executed one command each: the staging clone (typed
        /// from the target with nullability dropped), its seq index, and the out-table.</summary>
        protected abstract IReadOnlyList<string> BuildStagingDdl(
            string tableRef, string stagingName, string outName, IReadOnlyList<string> columns);

        /// <summary>The set-based statements applying one op-group, in order.</summary>
        protected abstract IReadOnlyList<StagedStatement> BuildGroupStatements(
            string tableRef, string stagingName, string outName, BulkOpGroup group);

        /// <summary>A scalar query returning a truthy value when any __conflict staged row has
        /// no out-table entry (its guarded write matched nothing).</summary>
        protected abstract string BuildConflictCheckSql(string stagingName, string outName);

        /// <summary>
        /// Optional statement to run after the staging load, before the transaction. PostgreSQL
        /// returns <c>ANALYZE</c> here: a freshly-filled temp table has no statistics, and
        /// without them the planner's join choice for the set-based UPDATE/DELETE is a coin
        /// flip between a hash join and a catastrophic nested loop (observed as bimodal
        /// 20ms/200ms batches). Engines with automatic stats return null.
        /// </summary>
        protected virtual string? BuildPostLoadSql(string stagingName) => null;

        public async Task<BulkBatchResult> ExecuteAsync(BulkBatchPlan plan, DbConnection connection, CancellationToken cancellationToken)
        {
            var dialect = Dialect;
            var suffix = Guid.NewGuid().ToString("N");
            var stagingName = $"bifrost_batch_{suffix}";
            var outName = $"bifrost_out_{suffix}";
            var tableRef = dialect.TableReference(plan.TableSchema, plan.TableDbName);

            BulkStagingLoad stagingLoad;
            try
            {
                stagingLoad = await StageAsync(connection, null, tableRef, stagingName, outName, plan, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not BulkBatchStagingException)
            {
                // Nothing has touched the target table; the temp tables die with the connection.
                throw new BulkBatchStagingException($"Bulk batch staging failed for '{tableRef}'.", ex);
            }

            int totalAffected;
            await ExecuteTextAsync(connection, null, dialect.BeginTransactionSql, cancellationToken);
            try
            {
                totalAffected = await ApplyAsync(connection, null, tableRef, stagingName, outName, plan, cancellationToken);
                await ExecuteTextAsync(connection, null, dialect.CommitTransactionSql, cancellationToken);
            }
            catch (BifrostExecutionError)
            {
                // The conflict probe's error: roll back here, as the catch-all below does.
                try { await ExecuteTextAsync(connection, null, dialect.RollbackTransactionSql, CancellationToken.None); }
                catch { /* the connection is being torn down; the server rolls back with it */ }
                throw;
            }
            catch
            {
                // Rollback must run even on cancellation so the session is left clean.
                try { await ExecuteTextAsync(connection, null, dialect.RollbackTransactionSql, CancellationToken.None); }
                catch { /* the connection is being torn down; the server rolls back with it */ }
                throw;
            }

            var (affectedSeqs, versions) = await ReadAffectedSeqsAsync(connection, null, outName, plan, cancellationToken);
            return new BulkBatchResult(totalAffected, affectedSeqs, stagingLoad) { RowVersions = versions };
        }

        /// <inheritdoc/>
        public async Task<BulkBatchResult?> TryExecuteInTransactionAsync(
            BulkBatchPlan plan, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            if (!transaction.SupportsSavepoints)
                return null;

            var dialect = Dialect;
            var suffix = Guid.NewGuid().ToString("N");
            var stagingName = $"bifrost_batch_{suffix}";
            var outName = $"bifrost_out_{suffix}";
            var tableRef = dialect.TableReference(plan.TableSchema, plan.TableDbName);

            var stagingLoad = await BulkBatchSavepoint.StageAsync(
                transaction, tableRef,
                () => StageAsync(connection, transaction, tableRef, stagingName, outName, plan, cancellationToken),
                () => DropStagingAsync(connection, transaction, stagingName, outName, CancellationToken.None),
                cancellationToken);

            // No BEGIN/COMMIT: the caller owns the transaction, and rolls it back on any throw,
            // the conflict probe's CONFLICT included.
            var totalAffected = await ApplyAsync(connection, transaction, tableRef, stagingName, outName, plan, cancellationToken);
            var (affectedSeqs, versions) = await ReadAffectedSeqsAsync(connection, transaction, outName, plan, cancellationToken);
            // The scope's connection outlives this batch, so its temp tables must not.
            await DropStagingAsync(connection, transaction, stagingName, outName, cancellationToken);
            return new BulkBatchResult(totalAffected, affectedSeqs, stagingLoad) { RowVersions = versions };
        }

        private async Task<BulkStagingLoad> StageAsync(
            DbConnection connection, DbTransaction? transaction, string tableRef, string stagingName, string outName,
            BulkBatchPlan plan, CancellationToken ct)
        {
            foreach (var ddl in BuildStagingDdl(tableRef, stagingName, outName, plan.StagingColumns))
                await ExecuteTextAsync(connection, transaction, ddl, ct);
            var load = transaction is null
                ? await LoadStagingAsync(connection, Dialect, stagingName, plan, ct)
                : await LoadStagingInTransactionAsync(connection, transaction, Dialect, stagingName, plan, ct);
            if (BuildPostLoadSql(stagingName) is { } postLoad)
                await ExecuteTextAsync(connection, transaction, postLoad, ct);
            await StagedKeyCollision.RefuseAsync(connection, transaction, Dialect, stagingName, plan, ct);
            return load;
        }

        /// <summary>The group statements, then the conflict probe; returns the summed affected count.</summary>
        private async Task<int> ApplyAsync(
            DbConnection connection, DbTransaction? transaction, string tableRef, string stagingName, string outName,
            BulkBatchPlan plan, CancellationToken ct)
        {
            var totalAffected = 0;
            foreach (var group in plan.Groups)
            {
                foreach (var statement in BuildGroupStatements(tableRef, stagingName, outName, group))
                {
                    await using var cmd = connection.CreateCommand();
                    cmd.Transaction = transaction;
                    cmd.CommandText = statement.Sql;
                    if (statement.BindFilter)
                        BindParameters(cmd, group.FilterParameters);
                    var affected = await cmd.ExecuteNonQueryAsync(ct);
                    if (statement.CountsTowardTotal)
                        totalAffected += affected;
                }
            }

            await using (var conflictCmd = connection.CreateCommand())
            {
                conflictCmd.Transaction = transaction;
                conflictCmd.CommandText = BuildConflictCheckSql(stagingName, outName);
                var conflicted = await conflictCmd.ExecuteScalarAsync(ct);
                if (IsTruthy(conflicted))
                {
                    // Same condition, same signal as the per-row path.
                    throw BifrostErrorSink.Sanitized(
                        "The concurrency token no longer matches — the row was modified or removed since it was read. Reload and retry.",
                        $"Lost update on '{plan.TableSchema}.{plan.TableDbName}'; concurrency token no longer matches.",
                        nameof(StagedBulkBatchExecutorBase), BifrostExecutionError.ConflictCode);
                }
            }
            return totalAffected;
        }

        private async Task<(List<int> Seqs, List<string>? Versions)> ReadAffectedSeqsAsync(
            DbConnection connection, DbTransaction? transaction, string outName, BulkBatchPlan plan, CancellationToken ct)
        {
            var affectedSeqs = new List<int>();
            var versions = plan.Groups.Any(g => g.ReturnsRowVersion) ? new List<string>() : null;
            var version = versions is null ? "" : $", {Dialect.EscapeIdentifier(VersionColumn)}";
            await using var readBack = connection.CreateCommand();
            readBack.Transaction = transaction;
            readBack.CommandText = $"SELECT {Dialect.EscapeIdentifier(SeqColumn)}{version} FROM {Dialect.EscapeIdentifier(outName)};";
            await using var reader = await readBack.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                affectedSeqs.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
                versions?.Add(reader.IsDBNull(1) ? "" : reader.GetString(1));
            }
            return (affectedSeqs, versions);
        }

        private async Task DropStagingAsync(
            DbConnection connection, DbTransaction transaction, string stagingName, string outName, CancellationToken ct)
        {
            foreach (var sql in BuildDropStagingSql(stagingName, outName))
                await ExecuteTextAsync(connection, transaction, sql, ct);
        }

        /// <summary>
        /// Drops the staging and out tables, for the in-transaction mode, whose connection
        /// outlives the batch. The default is <c>DROP TABLE IF EXISTS</c>; MySQL overrides it with
        /// <c>DROP TEMPORARY TABLE</c>, which never commits implicitly.
        /// </summary>
        protected virtual IReadOnlyList<string> BuildDropStagingSql(string stagingName, string outName)
            => new[]
            {
                $"DROP TABLE IF EXISTS {Dialect.EscapeIdentifier(stagingName)};",
                $"DROP TABLE IF EXISTS {Dialect.EscapeIdentifier(outName)};",
            };

        /// <summary>
        /// The staging load inside a caller's transaction. The default is the chunked
        /// parameterized INSERT, enlisted in <paramref name="transaction"/>; a provider whose
        /// streaming load can enlist overrides it.
        /// </summary>
        protected virtual Task<BulkStagingLoad> LoadStagingInTransactionAsync(
            DbConnection connection, DbTransaction transaction, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct)
            => LoadChunkedInTransactionAsync(connection, transaction, dialect, stagingName, plan, ct);

        /// <summary>The chunked load enlisted in a caller's transaction, reported as chunked.</summary>
        protected static async Task<BulkStagingLoad> LoadChunkedInTransactionAsync(
            DbConnection connection, DbTransaction transaction, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct)
        {
            await LoadStagingChunkedAsync(connection, transaction, dialect, stagingName, plan, ct);
            return BulkStagingLoad.Chunked("the provider streams only outside a caller's transaction");
        }

        /// <summary>
        /// The staging load strategy: stream through the provider's bulk-load protocol first
        /// (<see cref="LoadStreamingOrChunkedAsync(DbConnection, ISqlDialect, string, BulkBatchPlan, Func{Task{string}}, CancellationToken)"/>) and fall back to the chunked parameterized
        /// INSERT (<see cref="LoadStagingChunkedAsync(DbConnection, ISqlDialect, string, BulkBatchPlan, CancellationToken)"/>). A provider MUST fall back to the chunked load
        /// (after clearing any partial rows) when streaming is unavailable or fails on a
        /// value the engine's parameter coercion would have accepted — streaming is a
        /// performance strategy, never a semantics change. Returns how the table was loaded,
        /// naming the reason whenever the stream was not used.
        /// </summary>
        protected abstract Task<BulkStagingLoad> LoadStagingAsync(
            DbConnection connection, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct);

        /// <summary>
        /// Runs a provider's streaming load (<paramref name="tryStream"/> returns null when it
        /// loaded every row, else why it did not) and, when it did not, the chunked load.
        /// </summary>
        protected static Task<BulkStagingLoad> LoadStreamingOrChunkedAsync(
            DbConnection connection, ISqlDialect dialect, string stagingName, BulkBatchPlan plan,
            Func<Task<string?>> tryStream, CancellationToken ct)
            => LoadStreamingOrChunkedAsync(connection, null, dialect, stagingName, plan, tryStream, ct);

        /// <summary>The same, with the chunked fallback enlisted in <paramref name="transaction"/>.</summary>
        protected static async Task<BulkStagingLoad> LoadStreamingOrChunkedAsync(
            DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, string stagingName, BulkBatchPlan plan,
            Func<Task<string?>> tryStream, CancellationToken ct)
        {
            var chunkedReason = await tryStream();
            if (chunkedReason is null)
                return BulkStagingLoad.Stream;
            await LoadStagingChunkedAsync(connection, transaction, dialect, stagingName, plan, ct);
            return BulkStagingLoad.Chunked(chunkedReason);
        }

        /// <summary>
        /// Loads the staged rows in chunked multi-row INSERTs. Every value binds as a named
        /// parameter (<c>@r&lt;row&gt;_&lt;col&gt;</c>) so the engine coerces CLR values under
        /// the same rules as the per-row path; chunk size keeps each command's parameter count
        /// under <see cref="MaxParametersPerChunk"/>. A staged column's placeholder takes the
        /// dialect's cast to the column's type (<see cref="BulkBatchPlan.StagingColumnTypes"/>),
        /// as the per-row insert's does: PostgreSQL refuses a text parameter for an enum or date
        /// column, and without the cast a valid batch the stream could not stage failed here too
        /// and ran on the per-row path.
        /// </summary>
        protected static Task LoadStagingChunkedAsync(
            DbConnection connection, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct)
            => LoadStagingChunkedAsync(connection, null, dialect, stagingName, plan, ct);

        /// <summary>The chunked load, each INSERT enlisted in <paramref name="transaction"/> when one is given.</summary>
        protected static async Task LoadStagingChunkedAsync(
            DbConnection connection, DbTransaction? transaction, ISqlDialect dialect, string stagingName, BulkBatchPlan plan, CancellationToken ct)
        {
            var columns = plan.StagingColumns;
            var columnList = string.Join(",",
                new[] { SeqColumn, OpColumn, GroupColumn, ConflictColumn }
                    .Concat(columns.Select(StagedColumn))
                    .Select(dialect.EscapeIdentifier));
            var valuesPerRow = 4 + columns.Count;
            var rowsPerChunk = Math.Max(1, MaxParametersPerChunk / valuesPerRow);

            for (var offset = 0; offset < plan.Rows.Count; offset += rowsPerChunk)
            {
                var chunk = plan.Rows.Skip(offset).Take(rowsPerChunk).ToList();
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                var tuples = new List<string>(chunk.Count);
                for (var r = 0; r < chunk.Count; r++)
                {
                    var row = chunk[r];
                    var placeholders = new List<string>(valuesPerRow);
                    void Bind(string name, object? value, string? dataType = null)
                    {
                        placeholders.Add(dialect.CastParameterReference("@" + name, dataType));
                        var p = cmd.CreateParameter();
                        p.ParameterName = name;
                        BifrostQL.Core.Resolvers.DbParameterBinder.SetValue(p, value);
                        cmd.Parameters.Add(p);
                    }
                    Bind($"r{r}_seq", row.Seq);
                    Bind($"r{r}_op", OpLetter(row.Op).ToString());
                    Bind($"r{r}_grp", row.Group);
                    Bind($"r{r}_cf", row.ConflictOnNoRows);
                    for (var c = 0; c < columns.Count; c++)
                        Bind($"r{r}_{c}", row.Values.TryGetValue(columns[c], out var v) ? v : null,
                            plan.StagingColumnTypes is { } types && c < types.Count ? types[c] : null);
                    tuples.Add($"({string.Join(",", placeholders)})");
                }
                cmd.CommandText =
                    $"INSERT INTO {dialect.EscapeIdentifier(stagingName)} ({columnList}) VALUES {string.Join(",", tuples)};";
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        private static void BindParameters(DbCommand cmd, IReadOnlyList<SqlParameterInfo> parameters)
        {
            foreach (var parameter in parameters)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = parameter.Name;
                BifrostQL.Core.Resolvers.DbParameterBinder.SetValue(p, parameter.Value);
                cmd.Parameters.Add(p);
            }
        }

        private static async Task ExecuteTextAsync(DbConnection connection, DbTransaction? transaction, string sql, CancellationToken ct)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static bool IsTruthy(object? scalar) => scalar switch
        {
            null or DBNull => false,
            bool b => b,
            _ => Convert.ToInt64(scalar, CultureInfo.InvariantCulture) != 0,
        };
    }
}
