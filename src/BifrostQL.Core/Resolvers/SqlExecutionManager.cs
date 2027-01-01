using System.Data.Common;
using System.Diagnostics;
using BifrostQL.Core.Model;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Observers;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Utils;
using GraphQL.Types;
using GraphQL.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Resolvers
{
    public interface ISqlExecutionManager
    {
        public ValueTask<object?> ResolveAsync(IBifrostFieldContext context, IDbTable table);

        /// <summary>
        /// Executes a pre-built GROUP BY aggregate query (see
        /// <see cref="QueryModel.GqlObjectQuery.GroupedAggregate"/>), applying the same
        /// filter transformers (tenant isolation, soft-delete) as row queries, and
        /// returns one <see cref="AggregateResultRow"/> per group.
        /// </summary>
        public ValueTask<IReadOnlyList<AggregateResultRow>> ResolveAggregateAsync(IBifrostFieldContext context, IDbTable table, GqlObjectQuery query);

        /// <summary>
        /// Executes a PIVOT: discovers the pivot column's distinct values within the
        /// caller's scope, then cross-tabulates. The same filter transformers (tenant
        /// isolation, soft-delete, policy row/column scope) as row queries constrain
        /// BOTH the distinct-value discovery and the pivot, so cross-tenant column
        /// headers and cell values can never leak. Returns the JSON payload
        /// <c>{ pivotColumn, rowKeys, columns, nullColumn, rows, truncated }</c>; <c>rows</c> holds at
        /// most the model's max-query-rows, ordered by the row keys, and <c>truncated</c>
        /// says more rows exist.
        /// </summary>
        public ValueTask<IReadOnlyDictionary<string, object?>> ResolvePivotAsync(IBifrostFieldContext context, IDbTable table, PivotRequest request);

        /// <summary>
        /// The pivot of <see cref="ResolvePivotAsync"/> for a programmatic caller with no GraphQL
        /// field (the seam behind <see cref="IQueryIntentExecutor.ExecutePivotAsync"/>): the same
        /// request build, transformer pass, cardinality guard, row window and crypto projection,
        /// run under <paramref name="userContext"/> on <paramref name="connFactory"/>.
        /// <paramref name="services"/> supplies the read chain's guards and key manager, as a
        /// request's services do on the GraphQL path.
        /// </summary>
        public ValueTask<IReadOnlyDictionary<string, object?>> ResolvePivotIntentAsync(
            IDbTable table, PivotRequest request, IDictionary<string, object?> userContext,
            IDbConnFactory connFactory, IServiceProvider? services, CancellationToken cancellationToken = default);

        /// <summary>
        /// Executes a pre-built trail read query (the generated <c>&lt;table&gt;History</c>
        /// field) against <paramref name="trackedTable"/>'s resolved history target.
        /// The entity discriminator (<c>entity = schema.table</c>) and, for a
        /// tenant-filtered tracked table, the caller's tenant predicate on the
        /// materialized scope column are applied HERE, unconditionally, before the
        /// standard filter transformer pass and SQL generation — so no resolver or
        /// argument shape can read another table's trail rows through a shared history
        /// table, and tenant scoping fails closed (no claim ⇒ zero rows).
        /// </summary>
        public ValueTask<object?> ResolveHistoryTrailAsync(IBifrostFieldContext context, IDbTable trackedTable, GqlObjectQuery query);

        /// <summary>
        /// Executes a programmatic (adapter-built) read query with no GraphQL
        /// document: the transformer pipeline — tenant isolation, soft-delete,
        /// policy row scope, and column read guards — is applied here,
        /// unconditionally, before parameterized SQL generation. This is the
        /// single execution seam for <see cref="IQueryIntentExecutor"/>; keeping
        /// transformer application inside the manager means an adapter cannot
        /// reach SQL without it. Read-only: <see cref="GqlObjectQuery"/> emits
        /// SELECT statements exclusively. Grouped-aggregate intents
        /// (<see cref="GqlObjectQuery.GroupedAggregate"/>) are supported: the
        /// same transformer pass constrains the WHERE before grouping, and the
        /// flat grouped result set (group keys + aggregate aliases) comes back
        /// as <see cref="QueryIntentResult.Rows"/>. Encrypted columns are
        /// projected through the same decrypt/mask policy as GraphQL reads
        /// (built from <paramref name="keyManager"/> and the caller's roles);
        /// with no key manager they redact rather than leak ciphertext.
        /// </summary>
        public ValueTask<QueryIntentResult> ExecuteIntentAsync(GqlObjectQuery query, IDictionary<string, object?> userContext, IDbConnFactory connFactory, CancellationToken cancellationToken = default, BifrostQL.Core.Crypto.EnvelopeKeyManager? keyManager = null);
    }

    public sealed class SqlExecutionManager : ISqlExecutionManager
    {
        private Task<List<GqlObjectQuery>>? _objectQueriesTask;
        private readonly object _objectQueriesLock = new();
        private readonly IDbModel _dbModel;
        private readonly ISchema _schema;
        private readonly IQueryTransformerService _transformerService;
        private readonly IQueryObservers? _observers;
        private readonly EngineMetrics? _engineMetrics;

        public SqlExecutionManager(
            IDbModel dbModel,
            ISchema schema,
            IQueryTransformerService transformerService,
            IQueryObservers? observers = null,
            EngineMetrics? engineMetrics = null)
        {
            _dbModel = dbModel;
            _schema = schema;
            _transformerService = transformerService;
            _observers = observers;
            _engineMetrics = engineMetrics;
        }

        // Engine self-metric wiring (Prometheus slice-5). The read-success + SQL-duration
        // instruments are fed by EngineMetricsQueryObserver on the AfterExecute phase; what the
        // observer seam cannot express — a request's error/denied OUTCOME (no error phase) and the
        // transformer-pipeline DURATION — is recorded directly here on the read execution path.
        // The scrape marks its own collection queries with EngineMetricsScrapeMarker; skipping them
        // keeps a scrape from measuring itself (criterion 3, no recursive measurement). Every record
        // method also gates on EngineMetrics.Enabled, so a host with no scrape surface pays nothing.
        private bool ShouldRecordEngineMetric(IDictionary<string, object?> userContext)
            => _engineMetrics is { Enabled: true }
               && !EngineMetricsScrapeMarker.IsPresent(userContext);

        private void RecordReadOutcome(IDictionary<string, object?> userContext, EngineRequestOutcome outcome)
        {
            if (ShouldRecordEngineMetric(userContext))
                _engineMetrics!.RecordRequest(EngineOperation.Read, outcome);
        }

        private void RecordReadTransformerDuration(IDictionary<string, object?> userContext, long startTimestamp)
        {
            if (ShouldRecordEngineMetric(userContext))
                _engineMetrics!.RecordTransformerDuration(
                    EngineOperation.Read, Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds);
        }

        public async ValueTask<object?> ResolveAsync(IBifrostFieldContext context, IDbTable dbTable)
        {
            // Record the request OUTCOME on the way out: read-success is the observer's (AfterExecute),
            // but error/denied never reach that phase, so they are recorded here. A cancelled request
            // is neither — the caller went away, not a failed request.
            try
            {
                return await ResolveCoreAsync(context, dbTable);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (BifrostExecutionError bex) when (bex.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            {
                RecordReadOutcome(context.UserContext, EngineRequestOutcome.Denied);
                throw;
            }
            catch
            {
                RecordReadOutcome(context.UserContext, EngineRequestOutcome.Error);
                throw;
            }
        }

        private async ValueTask<object?> ResolveCoreAsync(IBifrostFieldContext context, IDbTable dbTable)
        {
            if (!context.HasSubFields)
                throw new ArgumentNullException(nameof(context) + ".SubFields");

            var alias = context.FieldAlias;
            var graphqlName = context.FieldName;

            // Sibling root fields resolve in parallel and share this manager, so a
            // bare `??=` could parse the document (and mutate SqlContext state) twice
            // under a race. Guard the one-time init with a double-checked lock; the
            // parse is the same for every field of one request, so the first computed
            // Task is reused by all.
            if (_objectQueriesTask == null)
            {
                lock (_objectQueriesLock)
                {
                    _objectQueriesTask ??= GetAllObjectQueries(context);
                }
            }
            var objectQueries = await _objectQueriesTask;
            // Bind by response key (alias, else field name): an unaliased field must not
            // match an aliased sibling of the same field, which carries other arguments
            // and another selection set.
            var responseKey = alias ?? graphqlName;
            var table = objectQueries.FirstOrDefault(t => (t.Alias ?? t.GraphQlName) == responseKey)
                ?? throw new BifrostExecutionError(
                    $"No parsed query node matched root field '{alias ?? graphqlName}'.");

            var userContext = context.UserContext;

            // Notify Parsed phase
            await NotifyAsync(QueryPhase.Parsed, dbTable, context, graphqlName, userContext, table.QueryType);

            // Apply filter transformers (tenant isolation, soft-delete, etc.)
            // Capture module arguments (e.g. _includeDeleted, _onlyDeleted) into the
            // user context under table-scoped keys for the matching transformers.
            //
            // Write into a per-call copy, not the shared request UserContext:
            // GraphQL.NET resolves sibling root fields in parallel, so mutating
            // the shared (non-thread-safe) Dictionary from concurrent resolvers
            // races. The scoped keys are ephemeral to this node's transform pass,
            // so a private overlay is the correct scope regardless.
            var scopedContext = UserContexts.Copy(userContext);
            Modules.ModuleApiRegistry.CaptureQueryArguments(context, dbTable, scopedContext);

            // A link read: re-read the link column beside the row so the stored value is compared
            // with the presented one exactly and in constant time once the rows are back.
            var linkCheck = PrepareLinkCheck(table, userContext);

            var transformStart = Stopwatch.GetTimestamp();
            await _transformerService.PrepareAsync(_dbModel, context.CancellationToken);
            _transformerService.ApplyTransformers(table, _dbModel, scopedContext);
            RecordReadTransformerDuration(userContext, transformStart);

            // Rewrite enum-name filter operands to their stored DB values before
            // SQL is generated, for the root table and every nested join.
            ApplyEnumFilterRewrite(table);

            // Notify Transformed phase
            await NotifyAsync(QueryPhase.Transformed, dbTable, context, graphqlName, userContext, table.QueryType,
                filter: table.Filter);

            var bifrost = new BifrostContextAdapter(context);
            var conFactory = bifrost.ConnFactory;

            var sw = Stopwatch.StartNew();
            var (data, sql) = await LoadDataInScopeAsync(table, conFactory, OperationWriteScope.Ambient(userContext), context.CancellationToken,
                beforeExecute: builtSql => NotifyAsync(QueryPhase.BeforeExecute, dbTable, context, graphqlName, userContext,
                    table.QueryType, filter: table.Filter, sql: builtSql));
            if (linkCheck is { } presented)
                DropUnlessLinkValueMatches(table, data, presented);
            await ApplyProviderComputedColumnsAsync(table, data, context, conFactory);
            sw.Stop();

            // Notify AfterExecute phase with timing data
            if (_observers is { Count: > 0 })
            {
                var totalRows = data.Values.Sum(v => v.data.Count);
                await NotifyAsync(QueryPhase.AfterExecute, dbTable, context, graphqlName, userContext, table.QueryType,
                    filter: table.Filter, sql: sql, rowCount: totalRows, duration: sw.Elapsed);
            }

            var enumColumns = _dbModel.EnumColumns;
            var logger = context.RequestServices?.GetService<ILogger<SqlExecutionManager>>();

            // Decrypt/mask projector for field-level encryption. Built per query from the
            // caller's roles so each caller sees the plaintext or the masked value the
            // column's unmask-role grants them. Absent key manager ⇒ encrypted columns
            // read as redacted (never ciphertext). No-op for models with no encrypted
            // columns (Project passes non-encrypted columns through).
            var cryptoRead = await Modules.Crypto.CryptoReadProjector.CreateAsync(
                _dbModel,
                context.RequestServices?.GetService<BifrostQL.Core.Crypto.EnvelopeKeyManager>(),
                ExtractRoles(userContext),
                context.CancellationToken);
            cryptoRead.EnsureReadable(table);

            if (table.IncludeResult)
            {
                var total = ReadTotalCount(data, table.KeyName) ?? 0;

                return new TableResult
                {
                    Total = total,
                    Offset = table.Offset,
                    Limit = table.Limit,
                    Data = new ReaderEnum(table, data, enumColumns, logger, cryptoRead)
                };
            }
            return new ReaderEnum(table, data, enumColumns, logger, cryptoRead);
        }

        public async ValueTask<IReadOnlyList<AggregateResultRow>> ResolveAggregateAsync(IBifrostFieldContext context, IDbTable dbTable, GqlObjectQuery query)
        {
            var grouped = query.GroupedAggregate
                ?? throw new BifrostExecutionError("ResolveAggregateAsync requires a grouped-aggregate query.");

            // Apply the same fail-closed filter transformers row queries get, into a
            // per-call context overlay (sibling root fields resolve in parallel; the
            // shared UserContext is not thread-safe). Tenant/soft-delete scope thus
            // constrains the grouped rows before aggregation.
            var scopedContext = UserContexts.Copy(context.UserContext);
            Modules.ModuleApiRegistry.CaptureQueryArguments(context, dbTable, scopedContext);
            await _transformerService.PrepareAsync(_dbModel, context.CancellationToken);
            _transformerService.ApplyTransformers(query, _dbModel, scopedContext);
            ApplyEnumFilterRewrite(query);

            var bifrost = new BifrostContextAdapter(context);
            var (data, _) = await LoadDataParameterizedAsync(query, bifrost.ConnFactory, context.CancellationToken);

            if (!data.TryGetValue(query.KeyName, out var tableData))
                return Array.Empty<AggregateResultRow>();

            return BuildAggregateRows(grouped, tableData.index, tableData.data, _dbModel.TypeMapper);
        }

        public async ValueTask<object?> ResolveHistoryTrailAsync(
            IBifrostFieldContext context, IDbTable trackedTable, GqlObjectQuery query)
        {
            // Re-resolve the history target through the same rule the change-history
            // writer uses. The resolver was wired against a resolved target at schema
            // build; a mismatch here means the model changed underneath the schema —
            // fail fast rather than read a table the writer is not writing.
            var config = Modules.History.HistoryConfig.FromTable(trackedTable);
            if (!config.RecordsHistory)
                throw new BifrostExecutionError(
                    $"Table '{trackedTable.TableSchema}.{trackedTable.DbName}' does not record change history; " +
                    "it has no trail to read.");

            var targetName = config.ResolveTargetName(_dbModel)
                ?? throw new BifrostExecutionError(
                    $"Table '{trackedTable.TableSchema}.{trackedTable.DbName}' records change history but no " +
                    $"'{Model.MetadataKeys.History.Table}' is configured on the table or on the model.");
            var target = ModelTableReference.Find(_dbModel, targetName)
                ?? throw new BifrostExecutionError(
                    $"The configured history table '{targetName}' was not found in the model.");
            if (!ReferenceEquals(target, query.DbTable))
                throw new BifrostExecutionError(
                    $"The trail read of '{trackedTable.TableSchema}.{trackedTable.DbName}' targets " +
                    $"'{query.DbTable.TableSchema}.{query.DbTable.DbName}', but its configured history table is " +
                    $"'{targetName}'.");

            // The trail holds the tracked table's rows: a caller its policy denies read
            // is refused the trail too.
            Modules.PolicyFilterTransformer.AssertTrailReadable(trackedTable, context.UserContext);

            // The entity discriminator: a shared history table holds many tables'
            // trails, and this field exposes exactly ONE of them. ANDed with the
            // client filter, so a filter can narrow within the tracked table's rows
            // but never widen to another table's.
            var forced = TableFilterFactory.Equals(
                target,
                Model.MetadataKeys.History.Column.Entity,
                $"{trackedTable.TableSchema}.{trackedTable.DbName}");

            // Tenant authorization, fail-closed. A tenant-filtered tracked table
            // materializes its tenant value into every trail row's scope column
            // (validated to exist at model load), so the trail is scoped by a plain
            // predicate on that column — derived from the SAME claim source as
            // TenantFilterTransformer, applied here where no argument shape can skip
            // it. No claim (or a null claim) means the caller's tenant is unknown:
            // zero rows, never everyone's trail. NULL-scope legacy rows are excluded
            // by the equality predicate itself — a row whose tenant is unknown fails
            // closed for scoped callers.
            var scopeColumn = Modules.History.HistoryConfig.ResolveTenantScopeColumn(trackedTable);
            if (scopeColumn is not null)
            {
                var claimKey = Modules.TenantFilterTransformer.ResolveTenantContextKey(_dbModel);
                if (!context.UserContext.TryGetValue(claimKey, out var tenant) || tenant is null)
                {
                    return new TableResult
                    {
                        Total = 0,
                        Offset = query.Offset,
                        Limit = query.Limit,
                        Data = Array.Empty<object?>(),
                    };
                }

                // A raw principal claim lands as a one-element string[]: coerce it to the scope
                // column's type exactly as TenantFilterTransformer.BuildFilter does, refusing a
                // multi-valued claim rather than binding an array the provider cannot map.
                forced = TableFilter.CombineAnd(forced, TableFilterFactory.Equals(target, scopeColumn,
                    ContextValueCoercer.Coerce(_dbModel.TypeMapper, target, scopeColumn, tenant)));
            }

            // Same fail-closed transformer pass as row queries over the TARGET table
            // (its own tenant/soft-delete/policy metadata still applies), into a
            // per-call overlay (sibling root fields resolve in parallel; the shared
            // UserContext is not thread-safe).
            var scopedContext = UserContexts.Copy(context.UserContext);
            Modules.ModuleApiRegistry.CaptureQueryArguments(context, target, scopedContext);
            await _transformerService.PrepareAsync(_dbModel, context.CancellationToken);
            _transformerService.ApplyTransformers(query, _dbModel, scopedContext);

            // The server's pins go on after the transformer pass, so a filter transformer's
            // QueryTransformContext.Filter is the client's filter alone. An AND narrows the
            // same either way.
            query.Filter = query.Filter is null ? forced : TableFilter.CombineAnd(query.Filter, forced);
            ApplyEnumFilterRewrite(query);

            var bifrost = new BifrostContextAdapter(context);
            var (data, _) = await LoadDataParameterizedAsync(query, bifrost.ConnFactory, context.CancellationToken);

            // Decrypt/mask projector — same construction as base-table reads, so a
            // trail row's columns obey the identical per-caller policy.
            var cryptoRead = await Modules.Crypto.CryptoReadProjector.CreateAsync(
                _dbModel,
                context.RequestServices?.GetService<BifrostQL.Core.Crypto.EnvelopeKeyManager>(),
                ExtractRoles(context.UserContext),
                context.CancellationToken);
            cryptoRead.EnsureReadable(query);
            cryptoRead.EnsureReadable(trackedTable);

            // The before/after images carry the TRACKED table's column values as
            // stored — for an encrypted column, the ciphertext envelope. Route each
            // such value through the same projector a base-table read uses, so the
            // caller sees exactly what a read of the row itself would show them
            // (plaintext for the unmask role, the column's mask otherwise) and never
            // the raw ciphertext as a decryption oracle.
            ProjectTrailImages(query, trackedTable, data, cryptoRead, context.UserContext);

            var total = ReadTotalCount(data, query.KeyName) ?? 0;

            var logger = context.RequestServices?.GetService<ILogger<SqlExecutionManager>>();
            return new TableResult
            {
                Total = total,
                Offset = query.Offset,
                Limit = query.Limit,
                Data = new ReaderEnum(query, data, _dbModel.EnumColumns, logger, cryptoRead),
            };
        }

        /// <summary>
        /// The <c>COUNT(*)</c> a node's <c>=&gt;count</c> result set carries, or null when
        /// the set is absent or empty: it exists only for an <c>IncludeResult</c> node whose
        /// total was asked for.
        /// </summary>
        private static int? ReadTotalCount(
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> data, string keyName)
            => data.TryGetValue(keyName + "=>count", out var countEntry)
               && countEntry.data.Count > 0 && countEntry.data[0].Length > 0
               && countEntry.data[0][0] is { } countObj
                ? Convert.ToInt32(countObj)
                : null;

        /// <summary>
        /// Rewrites the selected <c>before</c>/<c>after</c> image cells in place so a
        /// caller sees exactly what a read of the tracked row would show them. Image
        /// keys are the tracked table's DB column names (the writer's contract). Each
        /// key is first projected through the tracked table's read disposition for
        /// <paramref name="userContext"/> (mask: value becomes null; refuse: key is
        /// dropped, the request is not refused; admin: untouched), and only a key the
        /// policy allows is then decrypted or masked through <paramref name="cryptoRead"/>
        /// when the column is encrypted. Other entries pass through byte-for-byte. The
        /// on-disk image is never changed: the trail stays complete for the audit and
        /// is projected per caller on the wire.
        /// </summary>
        private static void ProjectTrailImages(
            GqlObjectQuery query,
            IDbTable trackedTable,
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> results,
            Modules.Crypto.CryptoReadProjector cryptoRead,
            IDictionary<string, object?> userContext)
        {
            var encryptedColumns = trackedTable.Columns
                .Where(c => !string.IsNullOrWhiteSpace(c.GetMetadataValue(Model.MetadataKeys.Crypto.Encrypt)))
                .Select(c => c.ColumnName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!results.TryGetValue(query.KeyName, out var tableData))
                return; // No row result set selected (e.g. a total-only query).

            var policy = PolicyConfigCollector.FromTable(trackedTable);
            var identity = PolicyIdentity.FromUserContext(userContext);
            var evaluator = new PolicyEvaluator();

            var imageOrdinals = query.ScalarColumns
                .Where(c => string.Equals(c.DbDbName, Model.MetadataKeys.History.Column.Before, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(c.DbDbName, Model.MetadataKeys.History.Column.After, StringComparison.OrdinalIgnoreCase))
                .Select(c => tableData.index.TryGetValue(c.GraphQlDbName, out var ordinal) ? ordinal : -1)
                .Where(ordinal => ordinal >= 0)
                .Distinct()
                .ToList();
            if (imageOrdinals.Count == 0)
                return;

            foreach (var row in tableData.data)
            {
                foreach (var ordinal in imageOrdinals)
                {
                    if (ordinal < row.Length)
                        row[ordinal] = ProjectImage(trackedTable, encryptedColumns, cryptoRead, evaluator, policy, identity, row[ordinal]);
                }
            }
        }

        private static object? ProjectImage(
            IDbTable trackedTable,
            IReadOnlySet<string> encryptedColumns,
            Modules.Crypto.CryptoReadProjector cryptoRead,
            PolicyEvaluator evaluator,
            TablePolicy policy,
            AppIdentity identity,
            object? cell)
        {
            if (cell is null || cell is DBNull)
                return cell;

            var json = cell.ToString();
            if (string.IsNullOrWhiteSpace(json))
                return cell;

            Dictionary<string, System.Text.Json.JsonElement>? image;
            try
            {
                image = System.Text.Json.JsonSerializer
                    .Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(json);
            }
            catch (System.Text.Json.JsonException)
            {
                // The image cannot be parsed, so its encrypted values cannot be
                // masked — refuse to return it rather than leak raw ciphertext.
                throw new BifrostExecutionError(
                    $"A history image of '{trackedTable.TableSchema}.{trackedTable.DbName}' is not valid JSON, so " +
                    "its encrypted values cannot be projected. Refusing to return the raw image.");
            }
            if (image is null)
                return cell;

            var projected = new Dictionary<string, object?>(image.Count, StringComparer.Ordinal);
            var changed = false;
            foreach (var (column, value) in image)
            {
                var disposition = evaluator.GetReadDisposition(policy, column, identity);
                if (disposition == ReadColumnDisposition.Refuse)
                {
                    changed = true;
                    continue;
                }
                if (disposition == ReadColumnDisposition.Mask)
                {
                    projected[column] = null;
                    changed = true;
                }
                else if (encryptedColumns.Contains(column) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    projected[column] = cryptoRead.Project(trackedTable, column, value.GetString());
                    changed = true;
                }
                else
                {
                    projected[column] = value;
                }
            }

            return changed ? System.Text.Json.JsonSerializer.Serialize(projected) : cell;
        }

        public ValueTask<IReadOnlyDictionary<string, object?>> ResolvePivotAsync(
            IBifrostFieldContext context, IDbTable table, PivotRequest request)
        {
            var bifrost = new BifrostContextAdapter(context);
            // Per-call overlay (sibling root fields resolve in parallel; the shared UserContext
            // is not thread-safe), carrying the field's arguments for module APIs.
            var scopedContext = UserContexts.Copy(context.UserContext);
            ModuleApiRegistry.CaptureQueryArguments(context, table, scopedContext);
            return ResolvePivotCoreAsync(
                table, request, scopedContext, bifrost.ConnFactory, context.RequestServices, context.CancellationToken);
        }

        public ValueTask<IReadOnlyDictionary<string, object?>> ResolvePivotIntentAsync(
            IDbTable table, PivotRequest request, IDictionary<string, object?> userContext,
            IDbConnFactory connFactory, IServiceProvider? services, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(userContext);
            ArgumentNullException.ThrowIfNull(connFactory);
            return ResolvePivotCoreAsync(
                table, request, UserContexts.Copy(userContext), connFactory, services, cancellationToken);
        }

        /// <summary>
        /// The one pivot execution behind the GraphQL field and the intent seam.
        /// <paramref name="scopedContext"/> is the caller's per-call copy of the user context.
        /// </summary>
        private async ValueTask<IReadOnlyDictionary<string, object?>> ResolvePivotCoreAsync(
            IDbTable table, PivotRequest request, IDictionary<string, object?> scopedContext,
            IDbConnFactory connFactory, IServiceProvider? services, CancellationToken cancellationToken)
        {
            var dialect = connFactory.Dialect;

            // Validate shape (column existence, pivot-not-in-rowKeys) before any SQL,
            // so a bad request fails fast with an authored message. The shape errors are
            // tagged as client-facing HERE — every message the two callees author is
            // built from the caller's own arguments — so no catch upstream needs to
            // treat a bare ArgumentException as forwardable: anywhere else that type is
            // an ambient driver/BCL fault whose text must stay server-side (invariant 3).
            PivotQueryConfig config;
            try
            {
                config = PivotQueryConfig.Create(request.PivotColumn, request.ValueColumn, request.Aggregate, request.RowKeys);
                config.ValidateColumns(table.ColumnLookup);
            }
            catch (ArgumentException ex)
            {
                throw new BifrostExecutionError(ex.Message);
            }

            // Fail-closed transformer pass into the per-call overlay. The referenced
            // columns ride along on the query so the guards assert them.
            //
            // EVERY referenced column is predicate-positioned, not read-positioned: the
            // row keys are the GROUP BY, the value column is the aggregate argument, and
            // the pivot column drives both a DISTINCT discovery query and the CASE arms.
            // Attaching them as ScalarColumns routed them through the read guard ONLY,
            // so the pivot accepted an envelope-encrypted column that `filter`, `_order`
            // and `_agg` all reject — and the discovery query then returned the distinct
            // CIPHERTEXT set with per-value row counts. PredicateColumns puts them in the
            // same position as the <table>Aggregate surface's group/value columns.
            var query = new GqlObjectQuery
            {
                DbTable = table,
                TableName = table.DbName,
                SchemaName = table.TableSchema,
                GraphQlName = table.GraphQlName,
                // An aggregate, so a link read (LinkRead.TryScope) refuses it like <table>Aggregate.
                QueryType = QueryType.Aggregate,
                Filter = request.Filter,
                PredicateColumns = request.ReferencedColumns.ToList(),
            };
            await _transformerService.PrepareAsync(_dbModel, cancellationToken);
            _transformerService.ApplyTransformers(query, _dbModel, scopedContext);
            ApplyEnumFilterRewrite(query);

            // A sum or an average of text or dates is not a number: the engine refused it with
            // driver text the client never saw (a generic failure). Say so in the caller's own
            // terms instead, after the guards above have accepted the column. MIN/MAX of text
            // and dates is meaningful and stays allowed.
            var valueColumn = table.ColumnLookup[config.ValueColumn];
            if (config.AggregateFunction is PivotAggregateFunction.Sum or PivotAggregateFunction.Avg
                && !Schema.AggregateSurface.IsNumeric(_dbModel.TypeMapper.GetGraphQlType(valueColumn.EffectiveDataType)))
                throw new BifrostExecutionError(
                    $"Pivot value '{valueColumn.GraphQlName}' is not a number, so it cannot be " +
                    $"{(config.AggregateFunction == PivotAggregateFunction.Sum ? "summed" : "averaged")}. " +
                    "Choose a numeric value column, or count, min or max it.");

            // Compile the combined filter (client AND tenant/policy/soft-delete) to a
            // single-table WHERE fragment, reusing the exact alias convention the row and
            // aggregate paths use (WHERE qualifies by table name; FROM uses TableReference).
            // A relationship filter would contribute a JOIN whose extra table makes the
            // pivot's unqualified CASE/GROUP BY columns ambiguous — reject it with steering
            // rather than emit ambiguous or subtly unscoped SQL.
            var parameters = new SqlParameterCollection();
            ParameterizedSql? filter = null;
            if (query.Filter != null)
            {
                var parts = query.Filter.RenderParts(_dbModel, dialect, parameters, null);
                if (parts.HasRelationship)
                    throw new BifrostExecutionError(
                        "Pivot filters can only reference the pivoted table's own columns, not related tables.");
                if (!string.IsNullOrWhiteSpace(parts.Where))
                    filter = new ParameterizedSql(" WHERE " + parts.Where, parts.Parameters);
            }

            var tableRef = dialect.TableReference(table.TableSchema, table.DbName);

            // (1) Discover the distinct pivot-column values WITHIN scope, then guard
            // cardinality — a hard error above the cap, never a silent truncation. The
            // discovery query is bounded to MaxPivotColumns + 1 rows so a high-cardinality
            // column (e.g. a unique id) cannot force the entire distinct set — potentially
            // millions of values — into memory before the cardinality guard below runs; the
            // +1 keeps the over-limit case distinguishable so the guard still fires.
            var distinctSql = PivotSqlGenerator.GenerateDistinctValuesSql(
                dialect, config.PivotColumn, tableRef, filter, limit: request.MaxPivotColumns + 1);
            var (_, distinctRows) = await ExecuteRawAsync(connFactory, distinctSql, cancellationToken);
            if (distinctRows.Count > request.MaxPivotColumns)
                throw new BifrostExecutionError(
                    $"Pivot column '{request.PivotColumnGraphQlName}' has {distinctRows.Count} distinct values in scope, " +
                    $"exceeding the limit of {request.MaxPivotColumns}. Add a filter to narrow the pivot column, " +
                    "or pivot on a lower-cardinality column.");
            // The CASE arms bind each value as the driver read it, so it compares as the
            // column's own type. The wire form (DbConvert) is only for the label: Npgsql reads
            // a date as DateOnly, whose ISO string bound as text failed the cross-tab with
            // "operator does not exist: date = text".
            var pivotValues = distinctRows.Select(r => r.Length > 0 && r[0] is not DBNull ? r[0] : null).ToList();

            // Each pivot value's label is a key of every row's `cells` object, so labels
            // must be unique. Two pivot values whose labels coincide (classically a NULL,
            // which takes the null label, alongside a literal equal to that label) cannot
            // both be held. Reject with an actionable message BEFORE running the pivot.
            // The result-set columns are aliased by position (PivotSqlGenerator.ColumnAlias),
            // so a label never names a result-set column and cannot collide with a row key.
            // On every dialect each label reaches the server only as a bound parameter.
            var pivotColumn = table.ColumnLookup[config.PivotColumn];
            var labels = pivotValues.Select(v => PivotLabel(ReaderEnum.DbConvert(v), pivotColumn, config.NullLabel)).ToList();
            var duplicate = labels
                .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
                throw new BifrostExecutionError(
                    $"Pivot of '{request.PivotColumnGraphQlName}' produces two output columns named '{duplicate.Key}' " +
                    "(two pivot values sharing a label — e.g. a NULL and a literal null label). " +
                    "Filter or rename one of the colliding values before pivoting.");
            var rowKeyMatchingAlias = config.GroupByColumns.FirstOrDefault(c =>
                Enumerable.Range(0, labels.Count).Any(i =>
                    string.Equals(c, PivotSqlGenerator.ColumnAlias(i), StringComparison.OrdinalIgnoreCase)));
            if (rowKeyMatchingAlias != null)
                throw new BifrostExecutionError(
                    $"Pivot row key '{rowKeyMatchingAlias}' collides with the pivot's reserved column names (__pivot_N).");

            // (2) Cross-tabulate with those values under the same scope filter. The
            // cross-tab is a GROUP BY over the row keys, so `rowKeys: [id]` is one output
            // row per table row: it obeys the same max-query-rows ceiling as a row read
            // (the GraphQL field takes no limit argument, so its window is the ceiling itself;
            // an intent caller may ask for fewer rows, never more), ordered by the row keys
            // so the window is deterministic. The window is a RowProbeWindow, as on every
            // capped surface: the fetch stays within the ceiling (one row of it is the
            // truncation sentinel), and a page past the ceiling is dropped and reported as
            // `truncated`.
            var window = RowProbeWindow.For(_dbModel, request.Limit ?? -1);
            var rowKeyOrder = config.GroupByColumns.Select(dialect.EscapeIdentifier).ToList();
            var pivotSql = PivotSqlGenerator.GeneratePivot(dialect, config, tableRef, pivotValues, filter, table.ColumnLookup[config.ValueColumn].DataType)
                .Append(dialect.Pagination(rowKeyOrder, offset: null, limit: window.Fetch));
            var (pivotIndex, pivotRows) = await ExecuteRawAsync(connFactory, pivotSql, cancellationToken);
            var truncated = window.HasMore(pivotRows.Count);
            if (truncated)
                pivotRows.RemoveAt(pivotRows.Count - 1);

            // Row-key cells are raw column values (a GROUP BY key), so they go out
            // through the same crypto projection every other read surface applies.
            // The filter guard above already rejects an encrypted column in any pivot
            // position, so this is the second line rather than the first — it holds
            // even in a host that registers no EncryptedColumnReadGuard. The pivot
            // COLUMN LABELS are deliberately not projected: they are the values the
            // cross-tab matched on (each is bound as that column's CASE WHEN parameter),
            // so rewriting them would misreport which value each column counts — the
            // filter guard is what keeps ciphertext out of that position.
            var readChain = await TableReadChain.ForAsync(
                services, _dbModel, table, scopedContext, ReadProjection.Client, cancellationToken: cancellationToken);

            // The label of the NULL pivot value, when one is in scope: a client tells
            // the NULL column from a text equal to the label by this, not by the label.
            var nullColumn = pivotValues.Contains(null) ? config.NullLabel : null;
            return BuildPivotPayload(config, request, labels, nullColumn, pivotIndex, pivotRows, truncated, readChain);
        }

        /// <summary>
        /// The label a pivot value takes as a key of each row's <c>cells</c>. Culture-invariant, so
        /// the same data gives the same keys on every host: <see cref="object.ToString()"/> wrote
        /// a <c>date</c> column's value (which SQL Server, Npgsql and MySqlConnector all hand back
        /// as <see cref="DateTime"/>) in the host's culture with a midnight time, such as
        /// <c>3/3/2026 12:00:00 AM</c>, and a decimal with the culture's separator. A <c>date</c>
        /// column's label is <c>yyyy-MM-dd</c>, the form <see cref="ReaderEnum.DbConvert"/> gives a
        /// <see cref="DateOnly"/>; any other date-time is ISO 8601 round-trip.
        /// </summary>
        internal static string PivotLabel(object? value, ColumnDto column, string nullLabel) => value switch
        {
            null => nullLabel,
            DateTime d when string.Equals(StringNormalizer.NormalizeType(column.DataType), "date", StringComparison.Ordinal)
                => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            DateTime d => d.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? nullLabel,
        };

        /// <summary>
        /// Runs one parameterized statement and materializes its single result set as
        /// (column-name → ordinal) index plus raw rows — the low-level read the GraphQL
        /// query path uses, exposed for the pivot's two raw <see cref="ParameterizedSql"/>
        /// statements (distinct discovery + cross-tab) which are not <see cref="GqlObjectQuery"/>s.
        /// </summary>
        private static async Task<(IDictionary<string, int> index, IList<object?[]> rows)> ExecuteRawAsync(
            IDbConnFactory connFactory, ParameterizedSql sql, CancellationToken cancellationToken)
        {
            await using var conn = connFactory.GetConnection();
            try
            {
                await conn.OpenAsync(cancellationToken);
                await using var command = conn.CreateCommand();
                command.CommandText = sql.Sql;
                DbParameterBinder.AddExtraParameters(command, sql.Parameters);

                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var index = Enumerable.Range(0, reader.FieldCount)
                    .ToDictionary(reader.GetName, i => i, StringComparer.OrdinalIgnoreCase);
                var rows = new List<object?[]>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = new object?[reader.FieldCount];
                    DbCell.ReadRow(reader, row);
                    rows.Add(row);
                }
                return (index, rows);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw BifrostExecutionError.FromDatabaseException(ex);
            }
        }

        /// <summary>
        /// Shapes the cross-tab result set into the JSON pivot payload. Row-key values
        /// are read by their DB column name and keyed by GraphQL name for a stable
        /// client contract; the pivot cell at position i is read from the positional alias
        /// <see cref="PivotSqlGenerator.ColumnAlias"/>(i) and keyed by <paramref name="labels"/>[i]
        /// (the value's string form, or the config's null label for NULL), already verified
        /// collision-free by the caller. <paramref name="nullColumn"/> is the entry of
        /// <paramref name="labels"/> that stands for SQL NULL, or null when no pivot value is NULL.
        /// </summary>
        private static IReadOnlyDictionary<string, object?> BuildPivotPayload(
            PivotQueryConfig config, PivotRequest request,
            IReadOnlyList<string> labels, string? nullColumn,
            IDictionary<string, int> index, IList<object?[]> rows, bool truncated,
            TableReadChain readChain)
        {
            var outRows = new List<object?>(rows.Count);
            foreach (var row in rows)
            {
                var rowObj = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < config.GroupByColumns.Count; i++)
                    rowObj[request.RowKeyGraphQlNames[i]] = readChain.ProjectValue(
                        config.GroupByColumns[i], ReadCell(index, row, config.GroupByColumns[i]));

                var cells = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var position = 0; position < labels.Count; position++)
                    cells[labels[position]] = ReadCell(index, row, PivotSqlGenerator.ColumnAlias(position));
                rowObj["cells"] = cells;
                outRows.Add(rowObj);
            }

            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["pivotColumn"] = request.PivotColumnGraphQlName,
                ["rowKeys"] = request.RowKeyGraphQlNames,
                ["columns"] = labels,
                ["nullColumn"] = nullColumn,
                ["rows"] = outRows,
                ["truncated"] = truncated,
            };
        }

        public async ValueTask<QueryIntentResult> ExecuteIntentAsync(
            GqlObjectQuery query,
            IDictionary<string, object?> userContext,
            IDbConnFactory connFactory,
            CancellationToken cancellationToken = default,
            BifrostQL.Core.Crypto.EnvelopeKeyManager? keyManager = null)
            => await ExecuteIntentAsync(query, userContext, connFactory, scope: null, cancellationToken, keyManager);

        /// <summary>
        /// The intent read, run on a mutation operation's shared connection and transaction
        /// when <paramref name="scope"/> is set, so the operation reads its own uncommitted
        /// writes. Every other step — transformers, guards, crypto projection — is identical.
        /// </summary>
        internal async ValueTask<QueryIntentResult> ExecuteIntentAsync(
            GqlObjectQuery query,
            IDictionary<string, object?> userContext,
            IDbConnFactory connFactory,
            OperationWriteScope? scope,
            CancellationToken cancellationToken,
            BifrostQL.Core.Crypto.EnvelopeKeyManager? keyManager)
        {
            // Same outcome recording as the GraphQL read path so adapter (intent) traffic is measured
            // too; scrape-internal collection queries carry the recursion marker and are skipped.
            try
            {
                return await ExecuteIntentCoreAsync(query, userContext, connFactory, scope, cancellationToken, keyManager);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (BifrostExecutionError bex) when (bex.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            {
                RecordReadOutcome(userContext, EngineRequestOutcome.Denied);
                throw;
            }
            catch
            {
                RecordReadOutcome(userContext, EngineRequestOutcome.Error);
                throw;
            }
        }

        private async ValueTask<QueryIntentResult> ExecuteIntentCoreAsync(
            GqlObjectQuery query,
            IDictionary<string, object?> userContext,
            IDbConnFactory connFactory,
            OperationWriteScope? scope,
            CancellationToken cancellationToken,
            BifrostQL.Core.Crypto.EnvelopeKeyManager? keyManager)
        {
            if (query.DbTable is null)
                throw new BifrostExecutionError(
                    "Query intent has no table: GqlObjectQuery.DbTable must be set.");

            // History targets are system tables: an adapter intent may not read
            // them directly — that would bypass the trail field's forced entity
            // discriminator, tenant scope predicate, and crypto image projection.
            // (Links cannot smuggle one in either: the model carries no
            // relationship links touching a history target.)
            if (Schema.HistorySurface.IsHistoryTarget(_dbModel, query.DbTable))
                throw new BifrostExecutionError(
                    $"Table '{query.DbTable.TableSchema}.{query.DbTable.DbName}' is a change-history table and is " +
                    "not directly queryable. Read a table's trail through its generated '<table>History' field.")
                { ErrorCode = BifrostExecutionError.AccessDeniedCode };

            // Grouped-aggregate SQL generation ignores joins entirely, so a
            // declared link on a grouped intent would be silently dropped —
            // fail fast instead of returning subtly unscoped-looking results.
            if (query.GroupedAggregate != null && query.Links.Count > 0)
                throw new BifrostExecutionError(
                    "Grouped-aggregate intents do not support linked tables; aggregate a single table.");

            // Materialize declared Links into executable Joins (idempotent for a
            // root-only query; the intent executor is the sole caller so a query
            // instance passes through exactly once).
            query.ConnectLinks(_dbModel);

            // Same fail-closed transformer pass as GraphQL row queries, into a
            // per-call overlay so a shared caller context is never mutated.
            var scopedContext = UserContexts.Copy(userContext);
            var transformStart = Stopwatch.GetTimestamp();
            await _transformerService.PrepareAsync(_dbModel, cancellationToken);
            _transformerService.ApplyTransformers(query, _dbModel, scopedContext);
            RecordReadTransformerDuration(userContext, transformStart);
            ApplyEnumFilterRewrite(query);

            // Same lifecycle notifications as the GraphQL path (minus Parsed — an
            // intent is never parsed), so audit/metrics observers see protocol-
            // adapter traffic too instead of silently skipping it.
            await NotifyIntentAsync(QueryPhase.Transformed, query, scopedContext, filter: query.Filter);

            var sw = Stopwatch.StartNew();
            var (data, sql) = await LoadDataInScopeAsync(query, connFactory, scope, cancellationToken,
                beforeExecute: builtSql => NotifyIntentAsync(QueryPhase.BeforeExecute, query, scopedContext,
                    filter: query.Filter, sql: builtSql));
            sw.Stop();

            await NotifyIntentAsync(QueryPhase.AfterExecute, query, scopedContext,
                filter: query.Filter, sql: sql,
                rowCount: data.Values.Sum(v => v.data.Count), duration: sw.Elapsed);

            if (!data.TryGetValue(query.KeyName, out var tableData))
                throw new BifrostExecutionError(
                    $"Query intent result set '{query.KeyName}' is missing from the execution results.");

            // Decrypt/mask projector — same construction as GraphQL base-table reads,
            // so an adapter intent obeys the identical per-caller crypto policy: the
            // unmask role (or admin) sees plaintext, everyone else the column's mask,
            // and raw ciphertext never leaves the seam (no key manager ⇒ redaction).
            var cryptoRead = await Modules.Crypto.CryptoReadProjector.CreateAsync(
                _dbModel, keyManager, ExtractRoles(userContext), cancellationToken);
            cryptoRead.EnsureReadable(query);

            var rows = new List<IReadOnlyDictionary<string, object?>>(tableData.data.Count);
            var booleans = BooleanColumns(query.DbTable, tableData.index.Keys);
            foreach (var row in tableData.data)
            {
                var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (column, ordinal) in tableData.index)
                {
                    if (ordinal < row.Length)
                        map[column] = IsMaskedColumn(query, query.DbTable, column)
                            ? null
                            : cryptoRead.Project(query.DbTable, column, IntentCell(row[ordinal], booleans, column));
                }
                rows.Add(map);
            }

            // Flatten forward single-link (many-to-one) joined columns into each root
            // row under a table-qualified key. ExecuteIntentAsync otherwise returns only
            // the root result set; a protocol adapter that declared a single-link join
            // (e.g. pgwire `SELECT ... JOIN parent ON child.fk = parent.pk`) needs the
            // joined scalars alongside the root row. Only single-column QueryType.Single
            // links are flattened — collection (one-to-many), composite, and m2m joins
            // are not row-flat and are rejected upstream.
            FlattenSingleLinkJoins(query, data, rows, cryptoRead);
            FlattenAggregateColumns(query, data, tableData, rows);

            var total = query.IncludeResult ? ReadTotalCount(data, query.KeyName) : null;

            return new QueryIntentResult { Rows = rows, TotalCount = total, Sql = sql };
        }

        /// <summary>
        /// Writes each root aggregate column (<see cref="GqlObjectQuery.AggregateColumns"/>)
        /// into its root row under <see cref="GqlAggregateColumn.FinalColumnGraphQlName"/>.
        /// Each aggregate ran as its own result set (<c>srcId</c> plus the value, grouped
        /// per parent row); it is matched to the root row by the column it joined on, the
        /// same correlation the GraphQL <c>_agg</c> reader uses. A row with no related rows
        /// gets <see cref="GqlAggregateColumn.NoRowsValue"/>, as on <c>_agg</c>. Without this the statement ran and its value was
        /// dropped, so an intent caller (MCP declared aggregate includes) never saw it.
        /// </summary>
        private static void FlattenAggregateColumns(
            GqlObjectQuery query,
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> data,
            (IDictionary<string, int> index, IList<object?[]> data) tableData,
            List<IReadOnlyDictionary<string, object?>> rows)
        {
            foreach (var aggregate in query.AggregateColumns)
            {
                if (aggregate.SqlKey is null || !data.TryGetValue(aggregate.SqlKey, out var aggregateData))
                    continue;
                var keyIndices = ReaderEnum.IndicesOf(aggregateData.index, aggregate.ResultKeyColumns);
                var parentKeyIndices = ReaderEnum.IndicesOf(tableData.index, aggregate.ParentKeyColumnDbNames);
                if (!aggregateData.index.TryGetValue(aggregate.FinalColumnGraphQlName, out var valueIndex)
                    || keyIndices is null || parentKeyIndices is null)
                    throw new BifrostExecutionError(
                        $"Aggregate '{aggregate.FinalColumnGraphQlName}' could not be correlated to its parent rows.");

                var byParent = JoinRowIndex.Build(aggregateData.data, keyIndices);
                for (var i = 0; i < rows.Count && i < tableData.data.Count; i++)
                {
                    var group = byParent.First(parentKeyIndices.Select(key => tableData.data[i][key]).ToArray());
                    var value = group is null ? aggregate.NoRowsValue : ReaderEnum.DbConvert(group[valueIndex]);
                    ((Dictionary<string, object?>)rows[i])[aggregate.FinalColumnGraphQlName] =
                        aggregate.ResultScalar is { } resultScalar
                            ? Schema.AggregateNumberGraphType.Coerce(value, resultScalar)
                            : value;
                }
            }
        }

        /// <summary>
        /// Merges forward single-link (many-to-one) joined columns into each flat root
        /// row. Each such join emitted a separate result set keyed by
        /// <see cref="TableJoin.JoinName"/> that projects the parent FK value as
        /// <see cref="JoinKeyNames.SrcIdSingle"/> plus the parent's selected columns; a
        /// single link yields at most one parent row per source key, so the merge is a
        /// well-defined per-row flatten (no cardinality fan-out). Joined columns land
        /// under a table-qualified key (<c>&lt;parentTable&gt;.&lt;col&gt;</c>) so they
        /// never overwrite a same-named root column, and go through the same crypto
        /// read projector as the root scalars. The key names the table, not the link,
        /// so two links to one table (billing and shipping address) would write the
        /// same keys and the second would overwrite the first: that intent is refused.
        /// </summary>
        private void FlattenSingleLinkJoins(
            GqlObjectQuery query,
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> data,
            List<IReadOnlyDictionary<string, object?>> rows,
            Modules.Crypto.CryptoReadProjector cryptoRead)
        {
            var flattened = query.Joins.Where(j => j.QueryType == QueryType.Single && !j.IsComposite).ToList();
            var sharedTable = flattened
                .GroupBy(j => j.ConnectedTable.DbTable.DbName, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1);
            if (sharedTable != null)
                throw new BifrostExecutionError(
                    $"A query intent cannot flatten more than one link to '{sharedTable.Key}': " +
                    "their columns would share the same row keys.");

            foreach (var join in flattened)
            {
                if (!data.TryGetValue(join.JoinName, out var joinData))
                    continue;
                if (!joinData.index.TryGetValue(JoinKeyNames.SrcIdSingle, out var srcIdx))
                    continue;

                var connectedTable = join.ConnectedTable.DbTable.DbName;
                var connectedCols = joinData.index
                    .Where(kv => !string.Equals(kv.Key, JoinKeyNames.SrcIdSingle, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var booleans = BooleanColumns(join.ConnectedTable.DbTable, connectedCols.Select(c => c.Key));

                // src_id (the parent FK value) → the single joined row.
                var bySrcId = new Dictionary<object, object?[]>();
                foreach (var jr in joinData.data)
                {
                    if (srcIdx >= jr.Length) continue;
                    var key = ReaderEnum.DbConvert(jr[srcIdx]);
                    if (key is not null) bySrcId.TryAdd(key, jr);
                }

                foreach (var row in rows)
                {
                    var map = (Dictionary<string, object?>)row;
                    if (!map.TryGetValue(join.FromColumn, out var fk) || fk is null) continue;
                    if (!bySrcId.TryGetValue(fk, out var jr)) continue;
                    foreach (var (colName, idx) in connectedCols)
                    {
                        if (idx >= jr.Length) continue;
                        map[$"{connectedTable}.{colName}"] =
                            IsMaskedColumn(join.ConnectedTable, join.ConnectedTable.DbTable, colName)
                                ? null
                                : cryptoRead.Project(join.ConnectedTable.DbTable, colName, IntentCell(jr[idx], booleans, colName));
                    }
                }
            }
        }

        /// <summary>
        /// The result-set columns of <paramref name="table"/> that GraphQL types <c>Boolean</c>
        /// (the model's type mapper, the decision the schema makes), or null when there are none.
        /// Result-set labels may be database or GraphQL names, so both name spaces resolve.
        /// </summary>
        private HashSet<string>? BooleanColumns(IDbTable table, IEnumerable<string> labels)
        {
            HashSet<string>? booleans = null;
            foreach (var label in labels)
            {
                var column = table.ColumnLookup.TryGetValue(label, out var byDb) ? byDb
                    : table.GraphQlLookup.TryGetValue(label, out var byGraphQl) ? byGraphQl
                    : null;
                if (column is not null && _dbModel.TypeMapper.GetGraphQlType(column.EffectiveDataType) == "Boolean")
                    (booleans ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(label);
            }
            return booleans;
        }

        /// <summary>
        /// One cell of an intent row, as every protocol adapter (OData, MCP, RESP, LDAP, feeds)
        /// serializes it: <see cref="ReaderEnum.DbConvert"/>, and a <c>Boolean</c> column's value
        /// as a <see cref="bool"/>. Engines without a boolean storage type hand back a number
        /// (SQLite <c>BOOLEAN</c> as <see cref="long"/> 0/1, MySQL <c>BIT(1)</c> as
        /// <see cref="ulong"/>), which the JSON doors wrote as <c>0</c>/<c>1</c> while GraphQL's
        /// Boolean scalar said <c>false</c>/<c>true</c>.
        /// </summary>
        private static object? IntentCell(object? raw, HashSet<string>? booleans, string label)
        {
            var value = ReaderEnum.DbConvert(raw);
            return booleans is not null && booleans.Contains(label) ? AsBoolean(value) : value;
        }

        /// <summary>
        /// A numeric 0 as <c>false</c> and 1 as <c>true</c>; any other value unchanged. A number
        /// other than 0 or 1 in a column typed Boolean (a SQLite <c>BOOLEAN</c> holding 2) is data,
        /// not a flag, so it stays the number it is rather than collapsing to <c>true</c>.
        /// </summary>
        internal static object? AsBoolean(object? value) => value switch
        {
            long or int or short or byte or sbyte or ulong or uint or ushort or decimal
                => Convert.ToDecimal(value, System.Globalization.CultureInfo.InvariantCulture) switch
                {
                    0m => false,
                    1m => true,
                    _ => value,
                },
            _ => value,
        };

        /// <summary>
        /// True when <paramref name="columnName"/> was masked for this caller on
        /// this query node (S4b: <c>read-requires</c> / <c>deny-mode: null</c>).
        /// The mask set recorded by the transformer pass is keyed by DB column
        /// name; result-set column labels may be GraphQL names, so both name
        /// spaces resolve before the lookup.
        /// </summary>
        private static bool IsMaskedColumn(GqlObjectQuery node, IDbTable table, string columnName)
        {
            var masked = ColumnMaskRegistry.For(node, table);
            if (masked is null || masked.Count == 0)
                return false;
            if (masked.Contains(columnName))
                return true;
            if (table.GraphQlLookup.TryGetValue(columnName, out var byGraphQl) && masked.Contains(byGraphQl.DbName))
                return true;
            if (table.ColumnLookup.TryGetValue(columnName, out var byDb) && masked.Contains(byDb.DbName))
                return true;
            return false;
        }

        /// <summary>
        /// Shapes the flat grouped result set into <see cref="AggregateResultRow"/>s.
        /// Group-key values are read by column GraphQL name; <c>_count</c> by its
        /// alias; each op group's values by their per-column aliases. Aggregate values
        /// keep the provider's CLR type: the field's own scalar coerces it
        /// (<see cref="Schema.AggregateSurface.ValueScalar"/>), so a Decimal column's
        /// SUM reaches the Decimal scalar exact instead of rounded through a double.
        /// </summary>
        private static IReadOnlyList<AggregateResultRow> BuildAggregateRows(
            GroupedAggregate grouped,
            IDictionary<string, int> index,
            IList<object?[]> rows,
            ITypeMapper typeMapper)
        {
            var valuesByOp = grouped.ValueColumns
                .GroupBy(v => v.OpGroup)
                .ToList();

            var result = new List<AggregateResultRow>(rows.Count);
            foreach (var row in rows)
            {
                var groupValues = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var group in grouped.GroupColumns)
                {
                    var key = ReadCell(index, row, group.GraphQlName);
                    groupValues[group.GraphQlName] = group.Grain is null
                        ? key
                        : Schema.AggregateSurface.DateBucketValue(key, group.Column, typeMapper);
                }

                int? count = null;
                if (grouped.IncludeCount && ReadCell(index, row, GroupedAggregate.CountAlias) is { } countValue)
                    count = CountToInt(countValue, Schema.AggregateSurface.CountField);

                var ops = new Dictionary<string, AggregateFields>(StringComparer.Ordinal);
                foreach (var opGroup in valuesByOp)
                {
                    var opValues = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var value in opGroup)
                    {
                        var cell = ReadCell(index, row, value.SqlAlias);
                        opValues[value.Column.GraphQlName] = value.Operation == Schema.AggregateOperationType.Count && cell is not null
                            ? CountToInt(cell, opGroup.Key)
                            : cell;
                    }
                    ops[opGroup.Key] = new AggregateFields { Values = opValues };
                }

                result.Add(new AggregateResultRow { GroupValues = groupValues, Count = count, Ops = ops });
            }
            return result;
        }

        /// <summary>
        /// A COUNT read back as the GraphQL <c>Int</c> (Int32) its field declares
        /// (<c>_count</c>, <c>_countDistinct</c>). A count past the Int range is
        /// implausible but must surface as a clean execution error, not a raw
        /// <see cref="OverflowException"/>, to match this layer's error contract.
        /// </summary>
        private static int CountToInt(object value, string field)
        {
            var count = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
            if (count > int.MaxValue)
                throw new BifrostExecutionError(
                    $"Aggregate count {count} exceeds the Int range of the {field} field.");
            return (int)count;
        }

        /// <summary>
        /// The cell under <paramref name="alias"/>. Every alias read here is one the
        /// generated SQL emitted, so a missing column is a generator/reader mismatch and
        /// throws — never a null cell standing in for data that was not read.
        /// </summary>
        private static object? ReadCell(IDictionary<string, int> index, object?[] row, string alias)
            => index.TryGetValue(alias, out var ordinal) && ordinal < row.Length
                ? ReaderEnum.DbConvert(row[ordinal])
                : throw new InvalidOperationException($"Pivot result set has no column '{alias}'.");

        /// <summary>
        /// Fires one query-observer phase notification. Centralizes the
        /// <c>_observers is { Count: &gt; 0 }</c> guard, the path-string computation
        /// (falling back to the field name when the path is empty), and the shared
        /// <see cref="QueryObserverContext"/> shape, so the per-phase call sites carry
        /// only the fields that phase contributes (filter/sql/rowCount/duration are
        /// null for the phases that don't provide them — matching the record's defaults).
        /// </summary>
        /// <summary>
        /// Observer notification for the intent path, which has no
        /// <see cref="IBifrostFieldContext"/>: the query's own path/name stand in.
        /// </summary>
        private async ValueTask NotifyIntentAsync(
            QueryPhase phase,
            GqlObjectQuery query,
            IDictionary<string, object?> userContext,
            TableFilter? filter = null,
            string? sql = null,
            int? rowCount = null,
            TimeSpan? duration = null)
        {
            if (_observers is not { Count: > 0 })
                return;

            await _observers.NotifyAsync(phase, new QueryObserverContext
            {
                Table = query.DbTable!,
                Model = _dbModel,
                UserContext = userContext,
                QueryType = query.QueryType,
                Path = string.IsNullOrEmpty(query.Path) ? query.GraphQlName : query.Path,
                Filter = filter,
                Sql = sql,
                RowCount = rowCount,
                Duration = duration,
            });
        }

        private async ValueTask NotifyAsync(
            QueryPhase phase,
            IDbTable dbTable,
            IBifrostFieldContext context,
            string graphqlName,
            IDictionary<string, object?> userContext,
            QueryType queryType,
            TableFilter? filter = null,
            string? sql = null,
            int? rowCount = null,
            TimeSpan? duration = null)
        {
            if (_observers is not { Count: > 0 })
                return;

            var pathStr = string.Join(".", context.Path);
            await _observers.NotifyAsync(phase, new QueryObserverContext
            {
                Table = dbTable,
                Model = _dbModel,
                UserContext = userContext,
                QueryType = queryType,
                Path = pathStr.Length > 0 ? pathStr : graphqlName,
                Filter = filter,
                Sql = sql,
                RowCount = rowCount,
                Duration = duration,
            });
        }

        /// <summary>
        /// Rewrites enum-name filter operands (e.g. <c>status: { _eq: ACTIVE }</c>) to
        /// their stored database values across the query tree — the root table and
        /// every nested join's connected table (<see cref="GqlObjectQuery.RecurseJoins"/>
        /// flattens the join tree). No-op when the model carries no enum columns.
        /// </summary>
        private void ApplyEnumFilterRewrite(GqlObjectQuery table)
        {
            if (_dbModel.EnumColumns is not { } enumCols)
                return;

            enumCols.RewriteFilterValues(table.Filter, table.DbTable);
            foreach (var join in table.RecurseJoins)
            {
                var connected = join.ConnectedTable;
                enumCols.RewriteFilterValues(connected.Filter, connected.DbTable);
            }
        }

        /// <summary>
        /// For a link caller's top-level read of a link object, the link value its filter presents,
        /// with the link column added to the read under <see cref="Auth.LinkRead.CheckAlias"/>; null
        /// for every other read. A filter that is not a link read returns null here and is refused
        /// by the transformer pass that follows (<see cref="Auth.LinkRead.TryScope"/>).
        /// </summary>
        private static string? PrepareLinkCheck(GqlObjectQuery query, IDictionary<string, object?> userContext)
        {
            if (Auth.LinkRead.CallerOf(userContext) is null)
                return null;
            var column = Auth.LinkRead.ColumnFor(query.DbTable);
            if (column is null)
                return null;
            string presented;
            try
            {
                presented = Auth.LinkRead.ValueFromFilter(query.Filter, query.DbTable, column);
            }
            catch (Auth.LinkReadRefusedException)
            {
                return null;
            }
            query.ProjectedPredicates.Add(new GqlObjectColumn(column.ColumnName, Auth.LinkRead.CheckAlias));
            return presented;
        }

        /// <summary>
        /// Answers a link read as empty (rows and total) unless it returned rows and every row's
        /// stored link value is exactly the presented one (<see cref="Auth.LinkRead.ValueMatches"/>). The database's <c>=</c> found the
        /// rows; under a case- or pad-insensitive collation it also finds values that differ, which
        /// this exact, constant-time comparison does not accept.
        /// </summary>
        private static void DropUnlessLinkValueMatches(
            GqlObjectQuery query,
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> data,
            string presented)
        {
            if (!data.TryGetValue(query.KeyName, out var rows))
                return;
            var allMatch = rows.index.TryGetValue(Auth.LinkRead.CheckAlias, out var at);
            foreach (var row in rows.data)
            {
                // Every row is compared, so the time taken does not show where a mismatch was.
                allMatch &= Auth.LinkRead.ValueMatches(presented, row[at] is DBNull ? null : row[at]);
            }
            // A read that returns no row reports a total of 0 too: otherwise a window past the
            // rows (`limit: 0`) would let the database's count confirm a value the exact match
            // never checked.
            if (allMatch && rows.data.Count > 0)
                return;
            data[query.KeyName] = (rows.index, new List<object?[]>());
            var countKey = query.KeyName + "=>count";
            if (data.TryGetValue(countKey, out var count) && count.data.Count > 0 && count.data[0].Length > 0)
                count.data[0][0] = 0;
        }

        private async Task<List<GqlObjectQuery>> GetAllObjectQueries(IBifrostFieldContext context)
        {
            var visitor = new SqlVisitor((GraphQLParser.AST.GraphQLOperationDefinition)context.Operation);
            var sqlContext = new SqlContext() { Variables = (Variables)context.Variables };
            await visitor.VisitAsync((GraphQLParser.AST.GraphQLDocument)context.Document, sqlContext);

            var newTables = sqlContext.GetFinalQueries(_dbModel);
            return newTables;
        }

        private Task<(IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> results, string sql)> LoadDataParameterizedAsync(
            GqlObjectQuery query, IDbConnFactory connFactory, CancellationToken cancellationToken)
            => LoadDataInScopeAsync(query, connFactory, scope: null, cancellationToken);

        // A separate name rather than an overload or optional parameter: tests invoke the
        // three-parameter form by reflection, by name.
        private async Task<(IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> results, string sql)> LoadDataInScopeAsync(
            GqlObjectQuery query, IDbConnFactory connFactory, OperationWriteScope? scope, CancellationToken cancellationToken,
            Func<string, ValueTask>? beforeExecute = null)
        {
            scope?.ThrowIfFaulted();
            var dialect = connFactory.Dialect;
            var parameters = new QueryModel.SqlParameterCollection();
            var sqlByName = new Dictionary<string, ParameterizedSql>();
            query.AddSqlParameterized(_dbModel, dialect, sqlByName, parameters);

            // Materialize to an ordered list so the emitted statement order and the
            // positional result-set names come from ONE structural snapshot. Reading
            // .Keys and .Values as two independent Dictionary enumerations left the
            // reader's set-name alignment resting on an unspecified enumeration order.
            var sqlList = sqlByName.ToList();
            var resultNames = sqlList.Select(p => p.Key).ToArray();
            string sql = string.Join(";\r\n", sqlList.Select(p => p.Value.Sql));

            // QueryPhase.BeforeExecute: observers see the exact statement text about to run.
            // They receive a string, so they cannot change what executes.
            if (beforeExecute is not null)
                await beforeExecute(sql);

            // An operation's read runs on its shared connection, inside its transaction; the
            // scope owns that connection, so it is neither opened nor disposed here.
            await using var ownConnection = scope is null ? connFactory.GetConnection() : null;
            var conn = scope?.Connection ?? ownConnection!;
            try
            {
                if (ownConnection is not null)
                    await conn.OpenAsync(cancellationToken);
                await using var command = conn.CreateCommand();
                command.CommandText = sql;
                command.Transaction = scope?.Transaction;

                DbParameterBinder.AddExtraParameters(command, parameters.Parameters);

                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var results = new Dictionary<string, (IDictionary<string, int> index, IList<object?[]> data)>();
                var resultIndex = 0;
                do
                {
                    var resultName = resultNames[resultIndex++];
                    var index = Enumerable.Range(0, reader.FieldCount).Select(i => (i, reader.GetName(i)))
                        .ToDictionary(x => x.Item2, x => x.i, StringComparer.OrdinalIgnoreCase);
                    var result = new List<object?[]>();
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        var row = new object?[reader.FieldCount];
                        DbCell.ReadRow(reader, row);
                        result.Add(row);
                    }

                    var currentResult = result.Count == 0 ?
                        (index, new List<object?[]>()) :
                        (index, result);
                    results.Add(resultName, currentResult);
                } while (await reader.NextResultAsync(cancellationToken));
                return (results, sql);
            }
            catch (OperationCanceledException ex)
            {
                // Propagate request aborts as-is so the pipeline can short-circuit;
                // wrapping them as execution errors would mask the cancellation.
                scope?.MarkFaulted(ex);
                throw;
            }
            catch (Exception ex)
            {
                var error = BifrostExecutionError.FromDatabaseException(ex);
                scope?.MarkFaulted(error);
                throw error;
            }
        }

        private async ValueTask ApplyProviderComputedColumnsAsync(
            GqlObjectQuery query,
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> results,
            IBifrostFieldContext context,
            IDbConnFactory connFactory)
        {
            var providers = context.RequestServices?.GetService<IComputedColumnProviders>() ?? ComputedColumnProviders.Empty;
            await ApplyProviderComputedColumnsForQueryAsync(query, query.KeyName, results, providers, context, connFactory);

            foreach (var join in query.RecurseJoins)
                await ApplyProviderComputedColumnsForQueryAsync(join.ConnectedTable, join.JoinName, results, providers, context, connFactory);
        }

        private async ValueTask ApplyProviderComputedColumnsForQueryAsync(
            GqlObjectQuery query,
            string resultName,
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> results,
            IComputedColumnProviders providers,
            IBifrostFieldContext context,
            IDbConnFactory connFactory)
        {
            var providerColumns = query.ScalarColumns
                .Where(c => c.ComputedColumn is { Kind: ComputedColumnKind.Provider })
                .ToArray();
            if (providerColumns.Length == 0)
                return;

            if (!results.TryGetValue(resultName, out var tableData))
                return;

            var windowRows = PagedWindowRowIndexes(query, tableData);

            foreach (var column in providerColumns)
            {
                if (!providers.TryGet(column.ComputedColumn!.ExpressionOrProvider, out var provider))
                    throw new BifrostExecutionError($"Computed column provider '{column.ComputedColumn.ExpressionOrProvider}' is not registered.");

                if (tableData.index.ContainsKey(column.GraphQlDbName))
                    continue;

                var newIndex = tableData.index.Count;
                tableData.index[column.GraphQlDbName] = newIndex;

                var rowCount = tableData.data.Count;
                var windowValues = provider is IBatchComputedColumnProvider batch
                    ? await ComputeBatchColumnValuesAsync(batch, query, column, tableData, windowRows, context, connFactory)
                    : await ComputeRowColumnValuesAsync(provider, query, column, tableData, windowRows, context, connFactory);
                var values = new object?[rowCount];
                for (var i = 0; i < windowRows.Count; i++)
                    values[windowRows[i]] = windowValues[i];

                for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
                {
                    var row = tableData.data[rowIndex];
                    var expanded = new object?[tableData.index.Count];
                    Array.Copy(row, expanded, row.Length);
                    expanded[newIndex] = values[rowIndex];
                    tableData.data[rowIndex] = expanded;
                }
            }
        }

        /// <summary>
        /// The rows a provider computes for. A paged nested collection keeps one carrier row
        /// for a parent whose window is empty, outside the window, only so the reader can take
        /// that parent's total from it (<see cref="ISqlDialect.ConnectedPaging"/>). No caller
        /// sees a carrier, so no provider computes for it and its value stays null. The
        /// row-number column is present exactly when the windowed statement ran.
        /// </summary>
        private static IReadOnlyList<int> PagedWindowRowIndexes(
            GqlObjectQuery query,
            (IDictionary<string, int> index, IList<object?[]> data) tableData)
        {
            if (!query.IncludeResult || !tableData.index.TryGetValue(PagedKeys.RowNumber, out var rowNumberIndex))
                return Enumerable.Range(0, tableData.data.Count).ToArray();

            var inWindow = new List<int>(tableData.data.Count);
            for (var rowIndex = 0; rowIndex < tableData.data.Count; rowIndex++)
            {
                if (GqlObjectQuery.IsInPagedWindow(Convert.ToInt64(tableData.data[rowIndex][rowNumberIndex]), query.Offset, query.Limit))
                    inWindow.Add(rowIndex);
            }
            return inWindow;
        }

        /// <summary>
        /// A batch provider sees the whole result set at once, so a value that needs its own
        /// read (EAV <c>_meta</c>) costs one query for the page rather than one per row.
        /// </summary>
        private async Task<IReadOnlyList<object?>> ComputeBatchColumnValuesAsync(
            IBatchComputedColumnProvider provider,
            GqlObjectQuery query,
            GqlObjectColumn column,
            (IDictionary<string, int> index, IList<object?[]> data) tableData,
            IReadOnlyList<int> rowIndexes,
            IBifrostFieldContext context,
            IDbConnFactory connFactory)
        {
            var rows = new IReadOnlyDictionary<string, object?>[rowIndexes.Count];
            for (var i = 0; i < rows.Length; i++)
                rows[i] = ToRowMap(tableData.data[rowIndexes[i]], tableData.index, skipColumn: column.GraphQlDbName);
            var values = await provider.ComputeBatchAsync(new ComputedColumnBatchContext
            {
                Model = _dbModel,
                Table = query.DbTable,
                Column = column.ComputedColumn!,
                Rows = rows,
                UserContext = context.UserContext,
                Services = context.RequestServices,
                ConnFactory = connFactory,
            }, context.CancellationToken);
            if (values.Count != rows.Length)
                throw new BifrostExecutionError(
                    $"Computed column provider '{provider.Name}' returned {values.Count} values for {rows.Length} rows.");
            return values;
        }

        private async Task<object?[]> ComputeRowColumnValuesAsync(
            IComputedColumnProvider provider,
            GqlObjectQuery query,
            GqlObjectColumn column,
            (IDictionary<string, int> index, IList<object?[]> data) tableData,
            IReadOnlyList<int> rowIndexes,
            IBifrostFieldContext context,
            IDbConnFactory connFactory)
        {
            // The provider contract is per-row, so a large result set would
            // otherwise mean one sequential await per row (N+1). Compute rows
            // with bounded parallelism instead: a fixed pool of workers pulls
            // row indexes off a shared counter, capping concurrent provider/DB
            // calls while keeping every worker busy. Values land in a side
            // array, so rows stay untouched during compute.
            return await ComputeColumnValuesAsync(rowIndexes.Count, async i =>
            {
                var rowMap = ToRowMap(tableData.data[rowIndexes[i]], tableData.index, skipColumn: column.GraphQlDbName);
                return await provider.ComputeAsync(new ComputedColumnContext
                {
                    Model = _dbModel,
                    Table = query.DbTable,
                    Column = column.ComputedColumn!,
                    Row = rowMap,
                    UserContext = context.UserContext,
                    Services = context.RequestServices,
                    ConnFactory = connFactory,
                }, context.CancellationToken);
            }, context.CancellationToken);
        }

        /// <summary>
        /// Computes one value per row with bounded parallelism: a fixed pool of at
        /// most <see cref="MaxComputeConcurrency"/> workers pulls row indexes off a
        /// shared counter and invokes <paramref name="computeFn"/>, capping concurrent
        /// provider/DB calls while keeping every worker busy. Results land in a side
        /// array indexed by row so the caller's rows stay untouched during compute.
        /// </summary>
        private static async Task<object?[]> ComputeColumnValuesAsync(
            int rowCount,
            Func<int, Task<object?>> computeFn,
            CancellationToken cancellationToken)
        {
            var values = new object?[rowCount];
            var workerCount = Math.Min(MaxComputeConcurrency, rowCount);
            if (workerCount > 0)
            {
                var nextRow = -1;
                var workers = new Task[workerCount];
                for (var w = 0; w < workerCount; w++)
                {
                    workers[w] = Task.Run(async () =>
                    {
                        int rowIndex;
                        while ((rowIndex = Interlocked.Increment(ref nextRow)) < rowCount)
                            values[rowIndex] = await computeFn(rowIndex);
                    }, cancellationToken);
                }
                await Task.WhenAll(workers);
            }
            return values;
        }

        /// <summary>
        /// Cap on concurrent per-row provider computations. Providers may run their
        /// own auxiliary queries (e.g. the EAV <c>_meta</c> provider), so unbounded
        /// parallelism could exhaust the connection pool or overwhelm the database.
        /// </summary>
        private const int MaxComputeConcurrency = 8;

        private static IReadOnlyDictionary<string, object?> ToRowMap(
            object?[] row,
            IDictionary<string, int> index,
            string skipColumn)
        {
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in index)
            {
                if (string.Equals(kv.Key, skipColumn, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kv.Value >= row.Length)
                    continue;
                result[kv.Key] = ReaderEnum.DbConvert(row[kv.Value]);
            }
            return result;
        }

        /// <summary>
        /// Reads the caller's roles from the user context (the <c>roles</c> claim),
        /// tolerating a single string, a typed list, or an untyped sequence — mirroring
        /// how the policy engine extracts roles. Used to decide field-encryption unmask.
        /// </summary>
        private static IReadOnlyList<string> ExtractRoles(IDictionary<string, object?> userContext)
        {
            if (userContext is null
                || !userContext.TryGetValue(Model.MetadataKeys.Auth.DefaultRolesContextKey, out var rolesValue)
                || rolesValue is null)
                return Array.Empty<string>();

            if (rolesValue is string single)
                return new[] { single };

            if (rolesValue is IEnumerable<string> typed)
                return typed.ToArray();

            if (rolesValue is System.Collections.IEnumerable sequence)
            {
                var result = new List<string>();
                foreach (var item in sequence)
                {
                    var role = item?.ToString();
                    if (!string.IsNullOrWhiteSpace(role))
                        result.Add(role);
                }
                return result;
            }

            return Array.Empty<string>();
        }
    }
}
