using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Fts;
using BifrostQL.Core.QueryModel;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Schema
{
    internal sealed class TableSchemaGenerator
    {
        private readonly IDbTable _table;
        private readonly ITypeMapper _typeMapper;
        private readonly EnumColumnMap? _enumColumns;
        private readonly QueryModel.ISqlDialect? _dialect;

        public TableSchemaGenerator(IDbTable table) : this(table, SchemaGenerator.DefaultTypeMapper)
        {
        }

        /// <param name="dialect">The model's dialect, which decides the columns <c>groupByGrain</c>
        /// can bucket; null offers none.</param>
        public TableSchemaGenerator(IDbTable table, ITypeMapper typeMapper, EnumColumnMap? enumColumns = null, QueryModel.ISqlDialect? dialect = null)
        {
            _table = table;
            _typeMapper = typeMapper;
            _enumColumns = enumColumns;
            _dialect = dialect;
        }

        /// <summary>The table this generator emits — lets <see cref="SchemaGenerator"/> gate per-table emission (e.g. history targets).</summary>
        internal IDbTable Table => _table;

        /// <summary>
        /// A column is emitted to the GraphQL surface unless its visibility
        /// metadata marks it hidden — mirroring the table-level hide rule
        /// (<c>visibility: hidden</c>) applied in <see cref="Model.DbModel.FromTables(List{Model.DbTable}, Model.IMetadataLoader, IReadOnlyCollection{Model.DbForeignKey}, IDictionary{string, IDictionary{string, object?}}?)"/>.
        /// Hidden columns remain in the model (joins, SQL, identity still use them);
        /// only schema emission omits them. Because per-profile models are built
        /// from each profile's metadata, this yields per-profile reduced column sets.
        /// </summary>
        private static bool IsColumnVisible(ColumnDto col) =>
            !col.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden);

        private IEnumerable<ColumnDto> VisibleColumns =>
            _table.Columns.Where(c => IsColumnVisible(c) && !IsBlindIndexTarget(c));

        /// <summary>
        /// The columns <paramref name="table"/>'s own row type and sort enum publish (not hidden,
        /// not a blind-index sibling). <see cref="QueryModel.LinkSortColumns"/> offers the same
        /// set of a parent table as link sort members.
        /// </summary>
        internal static IEnumerable<ColumnDto> PublishedColumns(IDbTable table)
        {
            var blindIndexTargets = BlindIndexColumns.TargetsOf(table);
            return table.Columns.Where(c => IsColumnVisible(c) && !blindIndexTargets.Contains(c.DbName));
        }

        /// <summary>
        /// Computed columns emitted for this table. The model is required so EAV
        /// parent tables surface their synthesized <c>_meta</c> provider column.
        /// </summary>
        private IEnumerable<ComputedColumnDefinition> ComputedColumnsFor(IDbModel model)
            => ComputedColumnConfigCollector.FromTable(_table, model);

        /// <summary>
        /// True when a single-link's FK column(s) on this table resolve to a
        /// lookup-table enum. Delegates to <see cref="EnumColumnMap.IsEnumLink"/>
        /// (single source of truth shared with <c>BifrostDispatcher</c>) so the
        /// suppression rule cannot drift between schema emission and resolver wiring.
        /// </summary>
        private bool IsEnumColumnLink(TableLinkDto link) =>
            _enumColumns != null && _enumColumns.IsEnumLink(_table, link);

        /// <summary>
        /// Which GraphQL emission surface a field type is being resolved for. Each
        /// selects a different base-type helper and enum-nullability convention.
        /// </summary>
        private enum FieldTypeKind
        {
            /// <summary>Output object type — enum honours <paramref>nullable</paramref>.</summary>
            Type,
            /// <summary>Mutation input type — enum honours <paramref>nullable</paramref>.</summary>
            Insert,
            /// <summary>Nested-sync input — every field optional; enum emitted bare.</summary>
            Sync,
            /// <summary>Filter input — enum maps to its FilterType…Input wrapper.</summary>
            Filter,
        }

        /// <summary>
        /// Resolves the GraphQL type name for a column on the given emission surface,
        /// folding the enum-column lookup and the per-surface base-type helper into one
        /// place. Enum columns resolve to their enum type name (with the surface's
        /// nullability convention); non-enum columns fall back to the matching
        /// <see cref="SchemaGenerator"/> helper. Each call site passes the exact
        /// nullability it previously computed, so the emitted type is unchanged.
        /// </summary>
        private string ResolveFieldType(ColumnDto column, bool nullable, FieldTypeKind kind)
        {
            if (_enumColumns != null && _enumColumns.TryGetEnumType(_table, column.ColumnName, out var enumName))
            {
                return kind switch
                {
                    FieldTypeKind.Filter => $"FilterType{enumName}Input",
                    FieldTypeKind.Sync => enumName,
                    _ => nullable ? enumName : enumName + "!",
                };
            }

            return kind switch
            {
                FieldTypeKind.Type => SchemaGenerator.GetGraphQlTypeName(column.EffectiveDataType, nullable, _typeMapper),
                FieldTypeKind.Insert or FieldTypeKind.Sync => SchemaGenerator.GetGraphQlInsertTypeName(column.EffectiveDataType, nullable, _typeMapper),
                FieldTypeKind.Filter => SchemaGenerator.GetFilterInputTypeName(column.EffectiveDataType, _typeMapper),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
            };
        }

        /// <summary>
        /// True when the column carries an AutoPopulate marker the server stamps: an audit
        /// populator (created/updated/deleted on/by) or <c>host</c> (the host's transformer).
        /// Its mutation-input field is emitted nullable regardless of the column's NOT NULL
        /// constraint.
        /// </summary>
        private static bool IsAutoPopulated(ColumnDto column)
            => MetadataKeys.AutoPopulate.IsServerStamped(column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker));

        /// <summary>
        /// True when some caller may see this column MASKED to null on read
        /// (S4b): the column carries <c>read-requires</c> (default mode masks)
        /// or is named in <c>policy-read-deny</c> with an effective
        /// <c>deny-mode: null</c>. A <c>deny-mode: refuse</c> override (column,
        /// then table) keeps the throw, and the column keeps its declared
        /// nullability.
        /// </summary>
        private bool MayBeMasked(ColumnDto column)
        {
            var mode = column.GetMetadataValue(MetadataKeys.Policy.DenyMode)
                ?? _table.GetMetadataValue(MetadataKeys.Policy.DenyMode);
            var refuse = string.Equals(mode?.Trim(), "refuse", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Policy.ReadRequires)))
                return !refuse;

            var readDeny = _table.GetMetadataValue(MetadataKeys.Policy.ReadDeny);
            if (string.IsNullOrWhiteSpace(readDeny) || refuse)
                return false;
            var denied = readDeny
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains(column.DbName, StringComparer.OrdinalIgnoreCase);
            return denied
                && string.Equals(mode?.Trim(), "null", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when <paramref name="column"/> is the table's tenant-filter column.
        /// TenantMutationTransformer pins its value server-side on every INSERT/UPDATE,
        /// so input types must not require the client to supply it.
        /// </summary>
        private bool IsTenantPinned(ColumnDto column)
            => _table.GetMetadataValue(MetadataKeys.Security.TenantFilter) is { } tenantColumn
               && string.Equals(tenantColumn.Trim(), column.DbName, StringComparison.OrdinalIgnoreCase);

        private HashSet<string>? _blindIndexTargets;

        /// <summary>
        /// The DB names of columns some encrypted column on this table names as its
        /// <c>blind-index</c> sibling. Those columns are derived server-side from the
        /// encrypted plaintext (EncryptOnWriteMutationTransformer) — a client-supplied
        /// value would desync or forge the search token — so they are excluded from
        /// every mutation input type, and the write path rejects them as a backstop.
        /// </summary>
        private HashSet<string> BlindIndexTargets => _blindIndexTargets ??=
            BlindIndexColumns.TargetsOf(_table);

        private bool IsBlindIndexTarget(ColumnDto column) =>
            BlindIndexTargets.Count > 0 && BlindIndexTargets.Contains(column.DbName);

        private bool IsConcurrencyToken(ColumnDto column) =>
            string.Equals(_table.GetMetadataValue(MetadataKeys.Concurrency.Token)?.Trim(), column.ColumnName,
                StringComparison.OrdinalIgnoreCase);

        private Auth.TablePolicy? _writePolicy;

        /// <summary>
        /// The table's authorization policy, parsed once per generation. Drives
        /// the E19 input-type shape: a column write-denied for EVERY caller
        /// (unconditional <c>policy-write-deny</c>, no roles) leaves the
        /// insert/update input types entirely — a NOT NULL server-computed column
        /// must not make the table un-insertable. A grant-conditional column
        /// (role-qualified deny, or <c>write-requires</c>) stays in the shared
        /// input type but is emitted optional, since a caller without the grant
        /// must be able to omit it. The mutation pipeline remains the backstop;
        /// this only shapes the schema.
        /// </summary>
        private Auth.TablePolicy WritePolicy =>
            _writePolicy ??= ParseWritePolicy();

        private Auth.TablePolicy ParseWritePolicy()
        {
            try
            {
                return Auth.PolicyConfigCollector.FromTable(_table);
            }
            catch (InvalidOperationException ex)
            {
                // Invalid policy config (e.g. an unrecognized policy-actions
                // token) must not break schema emission: ModelConfigValidator
                // fails the model load fast in production, and the mutation
                // pipeline re-parses at write time and fails CLOSED there.
                // The schema simply applies no input-type shaping — but a
                // silent fallback in a security-adjacent path is not
                // acceptable, so the detail is logged at Warning.
                Resolvers.BifrostErrorSink.Logger?.LogWarning(
                    ex,
                    "Write policy parse failed for {Schema}.{Table}; emitting schema with no input-type shaping.",
                    _table.TableSchema,
                    _table.DbName);
                return Auth.TablePolicy.None;
            }
        }

        private bool IsUnconditionallyWriteDenied(ColumnDto column) =>
            WritePolicy.WriteDenyColumns.Contains(column.DbName)
            && WritePolicy.WriteDenyRoles.Count == 0;

        private bool IsGrantConditionalWrite(ColumnDto column) =>
            (WritePolicy.WriteDenyColumns.Contains(column.DbName)
             && WritePolicy.WriteDenyRoles.Count > 0)
            || WritePolicy.WriteRequires.ContainsKey(column.DbName);

        public string GetTableFieldDefinition()
        {
            var moduleArgs = Modules.ModuleApiRegistry.QueryArgumentsSdl(_table);
            return
                $"{_table.GraphQlName}(limit: Int, offset: Int, sort: [{_table.TableColumnSortEnumName}!] filter: {_table.TableFilterTypeName} _primaryKey: [String]{moduleArgs}): {_table.GraphQlName}_paged";
        }

        /// <summary>
        /// Root query field for this table's GROUP BY aggregate:
        /// <c>&lt;table&gt;Aggregate(limit, offset, filter, groupBy, groupByGrain, orderBy): [&lt;table&gt;_aggregate!]!</c>.
        /// groupBy reuses the schema-derived column enum, so callers can never pass an
        /// arbitrary column string; groupByGrain names only the columns the dialect can bucket
        /// by date, and is absent when the table has none. Returned separately from
        /// <see cref="GetTableFieldDefinition"/> so the row query shape is unchanged.
        /// <c>limit</c>/<c>offset</c> page the GROUP window (ordered by the orderBy measures,
        /// then the group keys); they can only narrow the server's <c>max-query-rows</c>
        /// ceiling, never raise it.
        /// </summary>
        public string GetAggregateFieldDefinition()
        {
            var grain = AggregateSurface.DateGrainColumns(_table, _dialect).Any()
                ? $", groupByGrain: [{AggregateSurface.GrainInputTypeName(_table)}!]"
                : "";
            return $"{AggregateSurface.AggregateFieldName(_table)}(limit: Int, offset: Int, filter: {_table.TableFilterTypeName}, groupBy: [{_table.ColumnEnumTypeName}!]{grain}, orderBy: [{AggregateSurface.OrderInputTypeName(_table)}!]): [{AggregateSurface.AggregateRowTypeName(_table)}!]!";
        }

        /// <summary>
        /// Root query field for this table's PIVOT:
        /// <c>&lt;table&gt;Pivot(rowKeys, pivotColumn, valueColumn, aggregate, filter): JSON!</c>.
        /// The three column arguments reuse the schema-derived column enum, so callers
        /// can never pass an arbitrary column string, and <c>aggregate</c> is the global
        /// <see cref="PivotSurface.AggregateEnumName"/> enum. The result is the
        /// <c>JSON</c> scalar because a pivot's output columns are discovered per request
        /// from the pivot column's distinct values and so cannot be a static GraphQL
        /// object type — the payload is <c>{ pivotColumn, rowKeys, columns, nullColumn, rows:[{ &lt;rowKey&gt;…, cells }], truncated }</c>.
        /// </summary>
        public string GetPivotFieldDefinition() =>
            $"{PivotSurface.PivotFieldName(_table)}(rowKeys: [{_table.ColumnEnumTypeName}!]!, pivotColumn: {_table.ColumnEnumTypeName}!, valueColumn: {_table.ColumnEnumTypeName}!, aggregate: {PivotSurface.AggregateEnumName}! = count, filter: {_table.TableFilterTypeName}): JSON!";

        /// <summary>
        /// Output types for the aggregate surface: one group-row type (every visible
        /// column as a nullable group key, plus <c>_count</c> and the value op groups)
        /// and, when the table has ≥1 numeric column, the shared aggregate-values type
        /// the op groups reference. A table with no numeric column omits the value op
        /// groups entirely rather than emit an empty (invalid) object type.
        /// </summary>
        public string GetAggregateTypeDefinitions()
        {
            var builder = new StringBuilder();
            var numericColumns = AggregateSurface.NumericColumns(_table, _typeMapper).ToList();
            var hasNumeric = numericColumns.Count > 0;

            builder.AppendLine($"type {AggregateSurface.AggregateRowTypeName(_table)} {{");
            foreach (var column in AggregateSurface.GroupableColumns(_table))
            {
                // Group keys project the raw column value, so use the underlying
                // scalar type (not the enum type an enum-FK column would map to) to
                // avoid coercing a stored key value against an enum.
                var keyType = SchemaGenerator.GetGraphQlTypeName(column.EffectiveDataType, true, _typeMapper);
                builder.AppendLine($"\t{column.GraphQlName} : {keyType}");
            }
            builder.AppendLine($"\t{AggregateSurface.CountField} : Int!");
            if (hasNumeric)
            {
                foreach (var (opGroup, _) in AggregateSurface.ValueOps)
                    builder.AppendLine($"\t{opGroup} : {AggregateSurface.AggregateFieldsTypeName(_table)}");
            }
            var groupable = AggregateSurface.GroupableColumns(_table).ToList();
            if (groupable.Count > 0)
                builder.AppendLine($"\t{AggregateSurface.CountDistinctField} : {AggregateSurface.CountDistinctTypeName(_table)}");
            builder.AppendLine("}");

            // _countDistinct: COUNT(DISTINCT col) over any column the surface groups by.
            if (groupable.Count > 0)
            {
                builder.AppendLine($"type {AggregateSurface.CountDistinctTypeName(_table)} {{");
                foreach (var column in groupable)
                    builder.AppendLine($"\t{column.GraphQlName} : Int");
                builder.AppendLine("}");
            }

            // orderBy: one measure (with its column, unless it is count) and a direction.
            builder.AppendLine($"input {AggregateSurface.OrderInputTypeName(_table)} {{");
            builder.AppendLine($"\tmeasure : {AggregateSurface.MeasureEnumName}!");
            builder.AppendLine($"\tcolumn : {_table.ColumnEnumTypeName}");
            builder.AppendLine($"\tdirection : {AggregateSurface.DirectionEnumName}! = asc");
            builder.AppendLine("}");

            // groupByGrain: a date column and the period it is bucketed into.
            var dateColumns = AggregateSurface.DateGrainColumns(_table, _dialect).ToList();
            if (dateColumns.Count > 0)
            {
                builder.AppendLine($"enum {AggregateSurface.DateColumnEnumName(_table)} {{ {string.Join(" ", dateColumns.Select(c => c.GraphQlName))} }}");
                builder.AppendLine($"input {AggregateSurface.GrainInputTypeName(_table)} {{");
                builder.AppendLine($"\tcolumn : {AggregateSurface.DateColumnEnumName(_table)}!");
                builder.AppendLine($"\tgrain : {QueryModel.DateGrains.EnumName}!");
                builder.AppendLine("}");
            }

            if (hasNumeric)
            {
                builder.AppendLine($"type {AggregateSurface.AggregateFieldsTypeName(_table)} {{");
                foreach (var column in numericColumns)
                    builder.AppendLine($"\t{column.GraphQlName} : {AggregateSurface.ValueScalar(_typeMapper.GetGraphQlType(column.EffectiveDataType))}");
                builder.AppendLine("}");
            }

            return builder.ToString();
        }

        /// <summary>
        /// Root query field for this table's change-history trail read:
        /// <c>&lt;table&gt;History(limit, offset, sort, filter): &lt;target&gt;_paged</c>.
        /// Generated ONLY when the table records history and its resolved history
        /// target exists in the model; every other table returns an empty string.
        /// The field reuses the history TARGET table's generated filter type, sort
        /// enum, and paged row type — the target is an ordinary published table, so
        /// the trail row shape is the documented history column contract and the
        /// filter vocabulary (entity_id equality, changed_at ranges, op, actor) is
        /// the same operator set every generated field carries. The entity
        /// discriminator and authorization predicates are applied server-side by the
        /// resolver, never via these arguments.
        /// </summary>
        public string GetHistoryFieldDefinition(IDbModel model)
        {
            var target = HistorySurface.ResolveReadTarget(model, _table);
            if (target is null)
                return string.Empty;

            return $"{HistorySurface.HistoryFieldName(_table)}(limit: Int, offset: Int, sort: [{target.TableColumnSortEnumName}!] filter: {target.TableFilterTypeName}): {target.GraphQlName}_paged";
        }

        public string GetTableTypeDefinition(IDbModel model)
        {
            var builder = new StringBuilder();
            builder.AppendLine($"type {_table.GraphQlName} {{");
            foreach (var column in VisibleColumns)
            {
                // A mask-able column (read-requires / policy-read-deny with
                // deny-mode: null) is emitted NULLABLE even when the underlying
                // column is NOT NULL: a caller without the grant receives null
                // for it, and a non-null GraphQL type would turn that mask into
                // an execution error.
                // A history table's copy of a withheld tracked column is masked the same way.
                // A MySQL zero date reads as null in a NOT NULL column too.
                var nullable = column.ReadsNull || MayBeMasked(column)
                    || Modules.History.HistoryTrailReader.MayBeWithheld(model, _table, column);
                var fieldType = ResolveFieldType(column, nullable, FieldTypeKind.Type);
                builder.AppendLine($"\t{column.GraphQlName} : {fieldType}");
            }

            foreach (var column in ComputedColumnsFor(model))
            {
                builder.AppendLine($"\t{column.Name} : {column.GraphQlType}");
            }

            builder.AppendLine($"_agg(operation: AggregateOperations! value: {_table.AggregateValueTypeName}!) : {AggregateNumberGraphType.TypeName}");
            // Track emitted relationship field names so self-referential tables
            // (single-link + multi-link both keyed by the same GraphQlName) don't
            // double-register the same field and crash schema build.
            var emittedLinkFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in _table.SingleLinks)
            {
                if (IsEnumColumnLink(link.Value)) continue;
                var fieldName = link.Value.ParentFieldName;
                if (!emittedLinkFields.Add(fieldName)) continue;
                builder.AppendLine($"\t{fieldName} : {link.Value.ParentTable.GraphQlName}");
            }
            foreach (var link in _table.MultiLinks)
            {
                var fieldName = link.Value.ChildFieldName;
                if (!emittedLinkFields.Add(fieldName)) continue;
                var child = link.Value.ChildTable;
                var childModuleArgs = Modules.ModuleApiRegistry.QueryArgumentsSdl(child);
                builder.AppendLine($"\t{fieldName}(filter: {child.TableFilterTypeName}, limit: Int, offset: Int, sort: [{child.TableColumnSortEnumName}!]{childModuleArgs}) : {child.GraphQlName}_paged");
            }
            foreach (var link in _table.ManyToManyLinks)
            {
                // The key is the field name: ManyToManyDetectionStrategy keeps it clear of
                // the table's columns and other links.
                if (!emittedLinkFields.Add(link.Key))
                    continue;
                var target = link.Value.TargetTable;
                var targetModuleArgs = Modules.ModuleApiRegistry.QueryArgumentsSdl(target);
                builder.AppendLine($"\t{link.Key}(filter: {target.TableFilterTypeName}, limit: Int, offset: Int, sort: [{target.TableColumnSortEnumName}!]{targetModuleArgs}) : {target.GraphQlName}_paged");
            }

            // The EAV-parent _meta field is now emitted through the ComputedColumns
            // loop above (synthesized by ComputedColumnConfigCollector.AddEavMeta),
            // so it resolves via the provider-computed-column pipeline rather than
            // being a dead schema-only stub.

            builder.AppendLine("}");

            return builder.ToString();
        }

        public string GetPagedTableTypeDefinition()
        {
            var builder = new StringBuilder();
            builder.AppendLine($"type {_table.GraphQlName}_paged {{");
            builder.AppendLine($"\tdata:[{_table.GraphQlName}]");
            builder.AppendLine("\ttotal: Int!");
            builder.AppendLine("\toffset: Int");
            builder.AppendLine("\tlimit: Int");
            builder.AppendLine("}");
            return builder.ToString();
        }

        public string GetTableColumnEnumDefinition()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"enum {_table.ColumnEnumTypeName} {{");
            foreach (var column in VisibleColumns)
            {
                sb.AppendLine($"    {column.GraphQlName},");
            }
            sb.AppendLine("}");
            return sb.ToString();
        }

        public string GetTableSortEnumDefinition()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"enum {_table.TableColumnSortEnumName} {{");
            foreach (var column in VisibleColumns)
            {
                sb.AppendLine($"    {column.GraphQlName}_asc,");
                sb.AppendLine($"    {column.GraphQlName}_desc,");
            }
            // To-one relationship columns: `<link>__<column>_asc` sorts by the parent row's
            // column, scoped by the parent table's read filters (LinkSortColumns).
            foreach (var target in QueryModel.LinkSortColumns.For(_table))
            {
                sb.AppendLine($"    {target.Name}_asc,");
                sb.AppendLine($"    {target.Name}_desc,");
            }
            // To-many relationships: `<link>__exists_desc` puts rows with a related row the
            // caller can read first, scoped by the child table's read filters (LinkSortColumns).
            foreach (var target in QueryModel.LinkSortColumns.ExistsFor(_table))
            {
                sb.AppendLine($"    {target.Name}_asc,");
                sb.AppendLine($"    {target.Name}_desc,");
            }
            sb.AppendLine("}");
            return sb.ToString();
        }

        public string GetFieldEnumReference()
        {
            return $"{_table.ColumnEnumTypeName}";
        }

        public string GetMutationParameterType(MutateActions action, IdentityType identityType, bool isDelete = false)
        {
            var result = new StringBuilder();
            var name = _table.GetActionTypeName(action);
            result.AppendLine($"input {name} {{");
            foreach (var (column, isNullable) in MutationInputColumns(action, identityType, isDelete))
            {
                var insertType = ResolveFieldType(column, isNullable, FieldTypeKind.Insert);
                result.AppendLine($"\t{column.GraphQlName} : {insertType}");
            }
            result.AppendLine("}");
            return result.ToString();
        }

        /// <summary>
        /// Whether the insert input has any field. A table whose every column the database fills
        /// (a lone identity or rowid key, computed columns) has none, and GraphQL has no empty
        /// input object, so its insert form is left out rather than breaking the whole schema.
        /// </summary>
        public bool HasInsertInput => MutationInputColumns(MutateActions.Insert, RowInputIdentity(MutateActions.Insert), false).Any();

        /// <summary><paramref name="forms"/> without the forms this table cannot offer (see <see cref="HasInsertInput"/>).</summary>
        public Modules.MutationForms OfferedForms(Modules.MutationForms forms)
        {
            if (HasInsertInput) return forms;
            forms &= ~Modules.MutationForms.Insert;
            // batch/delta would carry nothing with no row form left; drop them with it.
            if ((forms & Modules.MutationForms.BatchRowForms) == Modules.MutationForms.None)
                forms &= ~Modules.MutationForms.Batch;
            if ((forms & Modules.MutationForms.DeltaRowForms) == Modules.MutationForms.None)
                forms &= ~Modules.MutationForms.Delta;
            return forms;
        }

        /// <summary>
        /// Why <paramref name="column"/> is left out of the <paramref name="action"/> row input
        /// type, or <see cref="RowInputExclusion.None"/> when it is in it. The one rule for the
        /// row input shape: <see cref="MutationInputColumns"/> emits by it, and
        /// <see cref="ReadOnlyColumnWriteRefusal"/> asks it why a name a client sent is missing.
        /// Hidden and blind-index columns come first: they are not published, so a name that is
        /// both hidden and computed is answered as hidden.
        /// </summary>
        private RowInputExclusion ExclusionFrom(ColumnDto column, MutateActions action, IdentityType identityType, bool isDelete)
        {
            if (!IsColumnVisible(column))
                return RowInputExclusion.Hidden;
            if (IsBlindIndexTarget(column))
                return RowInputExclusion.BlindIndex;
            if (identityType == IdentityType.None && column.IsIdentity)
                return RowInputExclusion.Identity;
            // A computed column is never written, with one exception: an engine-managed
            // concurrency token (SQL Server rowversion) rides the update input so the
            // client can send the version it read; the transformer guards on it and
            // drops it from the SET.
            if (column.IsComputed && !(action == MutateActions.Update && IsConcurrencyToken(column)))
                return RowInputExclusion.Computed;
            // E19: a column no caller may write leaves the insert/update
            // input types; a delete input keeps every column (keys).
            if (!isDelete && IsUnconditionallyWriteDenied(column))
                return RowInputExclusion.WriteDenied;
            return RowInputExclusion.None;
        }

        /// <summary>
        /// Why <paramref name="column"/> is left out of the tree inputs (<c>&lt;t&gt;_sync_insert</c>,
        /// <c>&lt;t&gt;_save</c>). Keys stay (optional): a row with a key is reconciled against the
        /// stored row. A column no caller may write leaves them as it leaves the row inputs (E19). An
        /// engine-managed concurrency token stays, as it does in the update input, because an existing
        /// row is updated with it; a new row's insert drops it.
        /// </summary>
        private RowInputExclusion TreeInputExclusion(ColumnDto column)
        {
            if (!IsColumnVisible(column))
                return RowInputExclusion.Hidden;
            if (IsBlindIndexTarget(column))
                return RowInputExclusion.BlindIndex;
            if (column.IsComputed && !IsConcurrencyToken(column))
                return RowInputExclusion.Computed;
            if (IsUnconditionallyWriteDenied(column))
                return RowInputExclusion.WriteDenied;
            return RowInputExclusion.None;
        }

        /// <summary>
        /// Why <paramref name="column"/> is left out of the <c>&lt;t&gt;_set</c> fieldset: a
        /// set-update never moves the row's identity, so keys and identity columns stay out with the
        /// columns no write may set.
        /// </summary>
        private RowInputExclusion SetInputExclusion(ColumnDto column)
        {
            if (!IsColumnVisible(column))
                return RowInputExclusion.Hidden;
            if (IsBlindIndexTarget(column))
                return RowInputExclusion.BlindIndex;
            if (column.IsComputed)
                return RowInputExclusion.Computed;
            if (column.IsIdentity)
                return RowInputExclusion.Identity;
            if (column.IsPrimaryKey)
                return RowInputExclusion.Key;
            if (IsUnconditionallyWriteDenied(column))
                return RowInputExclusion.WriteDenied;
            return RowInputExclusion.None;
        }

        /// <summary>
        /// Every input type of <paramref name="table"/> whose fields are its columns, by GraphQL type
        /// name, with the rule that says why a column is not a field of it. The emitters build each
        /// type by the same rule, so <see cref="ReadOnlyColumnWriteRefusal"/> reads the schema's own
        /// reasons rather than a copy.
        /// </summary>
        internal static IReadOnlyDictionary<string, Func<ColumnDto, RowInputExclusion>> ColumnInputTypes(IDbTable table)
        {
            var generator = new TableSchemaGenerator(table);
            var types = new Dictionary<string, Func<ColumnDto, RowInputExclusion>>(StringComparer.Ordinal);
            foreach (var action in new[] { MutateActions.Insert, MutateActions.Update, MutateActions.Upsert })
                types[table.GetActionTypeName(action)] = column =>
                    generator.ExclusionFrom(column, action, RowInputIdentity(action), isDelete: false);
            if (InsertFileColumns(table).Count > 0)
                types[InsertWithFilesTypeNameFor(table)] = types[table.GetActionTypeName(MutateActions.Insert)];
            types[NestedSyncInsertTypeNameFor(table)] = generator.TreeInputExclusion;
            types[NestedSaveTypeNameFor(table)] = generator.TreeInputExclusion;
            types[SetTypeNameFor(table)] = generator.SetInputExclusion;
            return types;
        }

        /// <summary>
        /// The columns an update of <paramref name="table"/> can SET to a value of the caller's: the
        /// update input's fields less the key, which addresses the row, an identity column, which
        /// no engine updates, a computed concurrency
        /// token, which rides the input only to be compared, and the columns the server stamps over
        /// whatever is sent (an audit stamp, the tenant column). A grant-conditional column is
        /// included: whether a given caller may write it is the policy's question, not the schema's.
        /// </summary>
        internal static IEnumerable<ColumnDto> UpdateSetColumns(IDbTable table)
        {
            var keys = table.KeyColumns?.Select(k => k.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return SetColumns(table, MutateActions.Update)
                .Where(column => !column.IsPrimaryKey && !keys.Contains(column.ColumnName));
        }

        /// <summary>
        /// The columns an insert into <paramref name="table"/> can SET to a value of the caller's: the
        /// insert input's fields less the ones the server stamps (<see cref="UpdateSetColumns"/>).
        /// A key the database does not generate is included.
        /// </summary>
        internal static IEnumerable<ColumnDto> InsertSetColumns(IDbTable table) =>
            SetColumns(table, MutateActions.Insert);

        private static IEnumerable<ColumnDto> SetColumns(IDbTable table, MutateActions action)
        {
            var generator = new TableSchemaGenerator(table);
            return table.Columns.Where(column =>
                !column.IsComputed && !column.IsIdentity && !generator.IsServerStamped(column)
                && generator.ExclusionFrom(column, action, RowInputIdentity(action), isDelete: false) == RowInputExclusion.None);
        }

        /// <summary>
        /// Whether the server stamps <paramref name="column"/> of <paramref name="table"/> on every
        /// write (an audit stamp, the tenant column), so a value of the caller's is never stored.
        /// </summary>
        internal static bool IsServerStamped(IDbTable table, ColumnDto column) =>
            new TableSchemaGenerator(table).IsServerStamped(column);

        private bool IsServerStamped(ColumnDto column) => IsAutoPopulated(column) || IsTenantPinned(column);

        /// <summary>
        /// The identity rule each row input type is built with: insert leaves identity columns
        /// out, update requires the key, upsert and delete take it optionally.
        /// </summary>
        internal static IdentityType RowInputIdentity(MutateActions action) => action switch
        {
            MutateActions.Insert => IdentityType.None,
            MutateActions.Update => IdentityType.Required,
            _ => IdentityType.Optional,
        };

        private IEnumerable<(ColumnDto Column, bool IsNullable)> MutationInputColumns(MutateActions action, IdentityType identityType, bool isDelete)
        {
            foreach (var column in _table.Columns)
            {
                if (ExclusionFrom(column, action, identityType, isDelete) != RowInputExclusion.None)
                    continue;

                var isNullable = action switch
                {
                    // An UPDATE sets only the columns it is given, so only the
                    // row key is required.
                    MutateActions.Update => !column.IsPrimaryKey,
                    // Upsert keeps its key required (it addresses the row);
                    // its other columns follow the insert rule, since it may insert.
                    MutateActions.Upsert when column.IsPrimaryKey => column.IsNullable,
                    // Insert: the database fills a NOT NULL column that declares
                    // a default, so only NOT NULL without one is required (identity
                    // is overridden below; computed columns never reach here).
                    _ => !column.RequiresInsertValue,
                };
                if (IsServerStamped(column))
                    isNullable = true;
                // Grant-conditional write (role-qualified deny or
                // write-requires): the shared input type must let a caller
                // without the grant omit the column.
                if (!isDelete && IsGrantConditionalWrite(column))
                    isNullable = true;
                if (column.IsIdentity)
                    isNullable = identityType switch
                    {
                        IdentityType.Optional => true,
                        // Required only as the row key (update addresses by key).
                        IdentityType.Required => !column.IsPrimaryKey,
                        IdentityType.None => true,
                        _ => throw new ArgumentOutOfRangeException(nameof(identityType), identityType, null)
                    };

                //All columns except primary keys are nullable for delete
                if (isDelete) isNullable = column.IsPrimaryKey == false;

                yield return (column, isNullable);
            }
        }

        /// <summary>
        /// The GraphQL input type name for a nested ("tree") insert rooted at this table.
        /// </summary>
        public string NestedSyncInsertTypeName => NestedSyncInsertTypeNameFor(_table);
        internal static string NestedSyncInsertTypeNameFor(IDbTable table) => $"{table.GraphQlName}_sync_insert";

        /// <summary>
        /// Emits the nested-insert input type: insertable scalar columns (all
        /// optional — foreign keys and polymorphic discriminators are auto-filled
        /// from the parent at execution) plus one child-collection field per
        /// multi-link referencing the child's own nested-insert type. Input types
        /// may reference each other cyclically, so no depth bound is needed in the
        /// schema; <see cref="Modules.TreeSyncOptions.MaxDepth"/> bounds runtime.
        /// </summary>
        public string GetNestedSyncInputType()
        {
            var result = new StringBuilder();
            result.AppendLine($"input {NestedSyncInsertTypeName} {{");
            foreach (var column in _table.Columns)
            {
                if (TreeInputExclusion(column) != RowInputExclusion.None)
                    continue;
                // Primary keys are included (optional): a row with a key is
                // reconciled against the existing row (update / orphan-detect);
                // a row without one is inserted.
                var syncType = ResolveFieldType(column, true, FieldTypeKind.Sync);
                result.AppendLine($"\t{column.GraphQlName} : {syncType}");
            }
            // Child collections — dedupe self-FK fields that share a GraphQlName.
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in _table.MultiLinks)
            {
                var fieldName = link.Value.ChildFieldName;
                if (!emitted.Add(fieldName)) continue;
                result.AppendLine($"\t{fieldName} : [{link.Value.ChildTable.GraphQlName}_sync_insert!]");
            }
            result.AppendLine("}");
            return result.ToString();
        }

        internal static string InsertWithFilesTypeNameFor(IDbTable table) => $"{table.GraphQlName}_insert_with_files";

        /// <summary>
        /// The columns an <c>insertWithFiles</c> takes file contents for: the insert input's columns
        /// that are themselves marked as file columns, by a <c>file</c> tag or their own
        /// <c>storage</c>. A table-level bucket alone names no column, so it offers none.
        /// </summary>
        internal static IReadOnlyList<ColumnDto> InsertFileColumns(IDbTable table)
        {
            var marked = table.Columns.Where(column =>
                !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.FileStorage.File))
                || !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Storage.Config))).ToList();
            if (marked.Count == 0)
                return marked;
            var generator = new TableSchemaGenerator(table);
            return marked.Where(column => generator.ExclusionFrom(
                column, MutateActions.Insert, RowInputIdentity(MutateActions.Insert), isDelete: false) == RowInputExclusion.None).ToList();
        }

        /// <summary>
        /// Emits <c>&lt;t&gt;_insert_with_files</c>: the insert input with each file column taking a
        /// <c>FileContentInput</c> instead of text, required where the insert requires the column.
        /// </summary>
        private string GetInsertWithFilesType()
        {
            var files = InsertFileColumns(_table);
            var result = new StringBuilder();
            result.AppendLine($"input {InsertWithFilesTypeNameFor(_table)} {{");
            foreach (var (column, isNullable) in MutationInputColumns(MutateActions.Insert, RowInputIdentity(MutateActions.Insert), false))
            {
                var type = files.Contains(column)
                    ? FileStorageSchemaExtensions.FileContentInputName + (isNullable ? "" : "!")
                    : ResolveFieldType(column, isNullable, FieldTypeKind.Insert);
                result.AppendLine($"\t{column.GraphQlName} : {type}");
            }
            result.AppendLine("}");
            return result.ToString();
        }

        /// <summary>The input type naming pair for the opt-in filtered set-update surface.</summary>
        public string SetTypeName => SetTypeNameFor(_table);
        public string UpdateWhereTypeName => UpdateWhereTypeNameFor(_table);
        internal static string SetTypeNameFor(IDbTable table) => $"{table.GraphQlName}_set";
        internal static string UpdateWhereTypeNameFor(IDbTable table) => $"{table.GraphQlName}_update_where";

        /// <summary>
        /// Emits the <c>&lt;t&gt;_set</c> fieldset input: every visible, writable, non-key
        /// column, ALL optional — a set-update writes only the fields supplied, and the
        /// row's identity can never be moved through it (no PK, no identity, no computed).
        /// </summary>
        public string GetSetParameterType()
        {
            var result = new StringBuilder();
            result.AppendLine($"input {SetTypeName} {{");
            foreach (var column in _table.Columns)
            {
                if (SetInputExclusion(column) != RowInputExclusion.None)
                    continue;
                var fieldType = ResolveFieldType(column, true, FieldTypeKind.Insert);
                result.AppendLine($"\t{column.GraphQlName} : {fieldType}");
            }
            result.AppendLine("}");
            return result.ToString();
        }

        /// <summary>
        /// Emits <c>&lt;t&gt;_update_where</c>: a required fieldset plus a required WHERE —
        /// reusing the table's read-side filter input, so the write grammar and the read
        /// grammar are one type. Emitted only for tables opted into filtered updates.
        /// </summary>
        public string GetUpdateWhereParameterType()
        {
            var result = new StringBuilder();
            result.AppendLine($"input {UpdateWhereTypeName} {{");
            result.AppendLine($"\tset: {SetTypeName}!");
            result.AppendLine($"\twhere: {_table.TableFilterTypeName}!");
            result.AppendLine("}");
            return result.ToString();
        }

        /// <summary>The explicit-ops graph save input's type name.</summary>
        public string NestedSaveTypeName => NestedSaveTypeNameFor(_table);
        internal static string NestedSaveTypeNameFor(IDbTable table) => $"{table.GraphQlName}_save";

        /// <summary>
        /// Emits the explicit-ops graph save input: the same optional column set as the
        /// sync input, plus <c>_op: bifrost_save_op</c> (insert|update|delete — absent
        /// means key-present-updates / key-absent-inserts) and one child collection per
        /// multi-link referencing the child's own save type. Unlike sync, nothing is
        /// inferred from database state and unlisted children are untouched.
        /// </summary>
        public string GetNestedSaveInputType()
        {
            var result = new StringBuilder();
            result.AppendLine($"input {NestedSaveTypeName} {{");
            result.AppendLine($"\t_op : bifrost_save_op");
            foreach (var column in _table.Columns)
            {
                if (TreeInputExclusion(column) != RowInputExclusion.None)
                    continue;
                var saveType = ResolveFieldType(column, true, FieldTypeKind.Sync);
                result.AppendLine($"\t{column.GraphQlName} : {saveType}");
            }
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in _table.MultiLinks)
            {
                var fieldName = link.Value.ChildFieldName;
                if (!emitted.Add(fieldName)) continue;
                result.AppendLine($"\t{fieldName} : [{link.Value.ChildTable.GraphQlName}_save!]");
            }
            result.AppendLine("}");
            return result.ToString();
        }

        /// <summary>The collection-diff save input's type name.</summary>
        public string DeltaTypeName => DeltaTypeNameFor(_table);
        internal static string DeltaTypeNameFor(IDbTable table) => $"{table.GraphQlName}_delta";

        /// <summary>The root mutation field for a table's batch write.</summary>
        internal static string BatchFieldName(IDbTable table) => $"{table.GraphQlName}_batch";

        /// <summary>The input type one batch action takes.</summary>
        internal static string BatchInputTypeName(IDbTable table) => $"batch_{table.GraphQlName}";

        /// <summary>
        /// Emits <c>&lt;t&gt;_delta</c>: the collection-diff save shape — a grid or sync
        /// diff's natural output — whose three optional lists reuse the existing per-verb
        /// input types and flatten onto the batch pipeline (one transaction, batch caps,
        /// duplicate policy, bulk fast path).
        /// </summary>
        /// <param name="rows">The row forms the delta carries (<c>mutation-forms</c>): an unlisted
        /// form's list is not offered.</param>
        public string GetDeltaParameterType(Modules.MutationForms rows = Modules.MutationForms.DeltaRowForms)
        {
            var result = new StringBuilder();
            result.AppendLine($"input {DeltaTypeName} {{");
            if (rows.HasFlag(Modules.MutationForms.Insert) && HasInsertInput)
                result.AppendLine($"\tinserted: [{_table.GetActionTypeName(MutateActions.Insert)}!]");
            if (rows.HasFlag(Modules.MutationForms.Update))
                result.AppendLine($"\tupdated: [{_table.GetActionTypeName(MutateActions.Update)}!]");
            if (rows.HasFlag(Modules.MutationForms.Delete))
                result.AppendLine($"\tdeleted: [{_table.GetActionTypeName(MutateActions.Delete)}!]");
            result.AppendLine("}");
            return result.ToString();
        }

        /// <param name="rows">The row forms a batch action carries (<c>mutation-forms</c>): an
        /// unlisted form is not an action field.</param>
        public string GetBatchMutationParameterType(Modules.MutationForms rows = Modules.MutationForms.BatchRowForms)
        {
            var result = new StringBuilder();
            var name = BatchInputTypeName(_table);
            result.AppendLine($"input {name} {{");
            if (rows.HasFlag(Modules.MutationForms.Insert) && HasInsertInput)
                result.AppendLine($"insert: {_table.GetActionTypeName(MutateActions.Insert)}");
            if (rows.HasFlag(Modules.MutationForms.Update))
                result.AppendLine($"update: {_table.GetActionTypeName(MutateActions.Update)}");
            if (rows.HasFlag(Modules.MutationForms.Upsert))
                result.AppendLine($"upsert: {_table.GetActionTypeName(MutateActions.Upsert)}");
            if (rows.HasFlag(Modules.MutationForms.Delete))
                result.AppendLine($"delete: {_table.GetActionTypeName(MutateActions.Delete)}");
            result.AppendLine("}");
            return result.ToString();
        }

        public string GetAggregateLinkDefinitions()
        {
            var builder = new StringBuilder();
            builder.AppendLine($"input {_table.AggregateValueTypeName} {{");
            builder.AppendLine($"column : {_table.ColumnEnumTypeName}");
            // Self-FK tables have a single-link and multi-link both keyed by the
            // same GraphQlName; dedupe so we don't re-register the same field.
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in _table.MultiLinks)
            {
                //For multi-links _table is the ParentTable
                var fieldName = link.Value.ChildFieldName;
                if (!emitted.Add(fieldName)) continue;
                builder.AppendLine($"\t{fieldName} : {link.Value.ChildTable.AggregateValueTypeName}");
            }
            foreach (var link in _table.SingleLinks)
            {
                //For single links _table is the ChildTable
                if (IsEnumColumnLink(link.Value)) continue;
                var fieldName = link.Value.ParentFieldName;
                if (!emitted.Add(fieldName)) continue;
                builder.AppendLine($"\t{fieldName} : {link.Value.ParentTable.AggregateValueTypeName}");
            }
            builder.AppendLine("}");

            return builder.ToString();
        }

        public string GetTableFilterDefinition()
        {
            StringBuilder builder = new StringBuilder();
            builder.AppendLine($"input {_table.TableFilterTypeName} {{");
            foreach (var column in VisibleColumns)
            {
                var filterType = ResolveFieldType(column, false, FieldTypeKind.Filter);
                builder.AppendLine($"\t{column.GraphQlName} : {filterType}");
            }
            // Filter-through-a-relationship is addressed by the LINK's field name, not
            // the parent table's: a table with two foreign keys to the same parent has
            // one field per key (billing_address / shipping_address) and no field named
            // for the table. Emitting the table name here produced a duplicate field and
            // failed schema construction outright for such a table.
            var emittedLinkFilters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var link in _table.SingleLinks)
            {
                if (IsEnumColumnLink(link.Value)) continue;
                var fieldName = link.Value.ParentFieldName;
                if (!emittedLinkFilters.Add(fieldName)) continue;
                builder.AppendLine($"\t{fieldName} : {link.Value.ParentTable.TableFilterTypeName}");
            }
            // Full-text search is TABLE-scoped (it spans several columns), so it belongs on
            // the table's filter input — NOT on any per-column FilterType…Input — and only
            // for tables that declare searchable columns (`search` metadata). A
            // non-searchable table's filter input is unchanged.
            if (FtsConfig.FromTable(_table).IsSearchable)
                builder.AppendLine($"\t{FilterOperators.Search} : String");
            builder.AppendLine($"and: [{_table.TableFilterTypeName}!]");
            builder.AppendLine($"or: [{_table.TableFilterTypeName}!]");
            builder.AppendLine("}");

            return builder.ToString();
        }

        /// <summary>
        /// The scalar this table's mutation field declares. Delegates to
        /// <see cref="MutationResultScalar"/>, which the resolver also uses to coerce
        /// the returned value — declaration and value must come from one rule or they
        /// drift, and the drift only shows on a table with an unusual key type.
        /// </summary>
        private string MutationResultType() => MutationResultScalar.Name(_table, _typeMapper);

        /// <summary>
        /// The table's mutation field, carrying exactly the <paramref name="forms"/> the model
        /// offers (<see cref="Modules.MutationFormsConfig"/>), and its <c>_batch</c> field when
        /// <c>batch</c> is among them.
        /// </summary>
        public string GetInputFieldDefinition(Modules.MutationForms forms = Modules.MutationForms.All)
        {
            forms = OfferedForms(forms);
            var result = new StringBuilder();

            var arguments = new List<string>();
            void Offer(Modules.MutationForms form, string argument)
            {
                if (forms.HasFlag(form)) arguments.Add(argument);
            }
            Offer(Modules.MutationForms.Insert, $"insert: {_table.GetActionTypeName(MutateActions.Insert)}");
            Offer(Modules.MutationForms.Update, $"update: {_table.GetActionTypeName(MutateActions.Update)}");
            Offer(Modules.MutationForms.Upsert, $"upsert: {_table.GetActionTypeName(MutateActions.Upsert)}");
            Offer(Modules.MutationForms.Delete, $"delete: {_table.GetActionTypeName(MutateActions.Delete)}");
            Offer(Modules.MutationForms.Sync, $"sync: {NestedSyncInsertTypeName}");
            Offer(Modules.MutationForms.Save, $"save: {NestedSaveTypeName}");
            Offer(Modules.MutationForms.Delta, $"delta: {DeltaTypeName}");
            Offer(Modules.MutationForms.PrimaryKey, "_primaryKey: [String]");
            // The filtered set-update argument exists ONLY for opted-in tables: absent
            // metadata means the surface is not merely disabled but unprobeable.
            if (Modules.FilteredUpdateConfig.IsEnabled(_table))
                arguments.Add($"updateWhere: {UpdateWhereTypeName}");
            // An insert form of its own: the file columns take contents, never a pointer.
            if (forms.HasFlag(Modules.MutationForms.Insert) && InsertFileColumns(_table).Count > 0)
                arguments.Add($"{Resolvers.MutationActionSelector.InsertWithFilesArgument}: {InsertWithFilesTypeNameFor(_table)}");
            // Every listed form was one this table cannot offer: it has no mutation field.
            if (arguments.Count == 0)
                return string.Empty;

            result.AppendLine(
                $"\t{_table.GraphQlName}({string.Join(", ", arguments)}{Modules.ModuleApiRegistry.MutationArgumentsSdl(_table)}) : {MutationResultType()}");

            if (forms.HasFlag(Modules.MutationForms.Batch))
                result.AppendLine($"{BatchFieldName(_table)}(actions: [{BatchInputTypeName(_table)}!]!{Modules.ModuleApiRegistry.MutationArgumentsSdl(_table)}) : Int");
            return result.ToString();
        }

        /// <summary>
        /// The input types the offered <paramref name="forms"/> reference, and no others: a row
        /// form's type when the form itself, <c>batch</c> or <c>delta</c> carries it, and each
        /// graph form's type only when it is offered. An unlisted form's input type is therefore
        /// not in the schema, so a request naming it fails validation.
        /// </summary>
        public string GetMutationInputTypes(Modules.MutationForms forms)
        {
            forms = OfferedForms(forms);
            var batchRows = forms.HasFlag(Modules.MutationForms.Batch) ? forms & Modules.MutationForms.BatchRowForms : Modules.MutationForms.None;
            var deltaRows = forms.HasFlag(Modules.MutationForms.Delta) ? forms & Modules.MutationForms.DeltaRowForms : Modules.MutationForms.None;
            var rowTypes = (forms | batchRows | deltaRows) & Modules.MutationForms.BatchRowForms;

            var result = new StringBuilder();
            if (rowTypes.HasFlag(Modules.MutationForms.Insert))
                result.AppendLine(GetMutationParameterType(MutateActions.Insert, RowInputIdentity(MutateActions.Insert)));
            if (rowTypes.HasFlag(Modules.MutationForms.Update))
                result.AppendLine(GetMutationParameterType(MutateActions.Update, RowInputIdentity(MutateActions.Update)));
            if (rowTypes.HasFlag(Modules.MutationForms.Upsert))
                result.AppendLine(GetMutationParameterType(MutateActions.Upsert, RowInputIdentity(MutateActions.Upsert)));
            if (rowTypes.HasFlag(Modules.MutationForms.Delete))
                result.AppendLine(GetMutationParameterType(MutateActions.Delete, RowInputIdentity(MutateActions.Delete), true));
            if (forms.HasFlag(Modules.MutationForms.Batch))
                result.AppendLine(GetBatchMutationParameterType(batchRows));
            if (forms.HasFlag(Modules.MutationForms.Delta))
                result.AppendLine(GetDeltaParameterType(deltaRows));
            if (forms.HasFlag(Modules.MutationForms.Sync))
                result.AppendLine(GetNestedSyncInputType());
            if (forms.HasFlag(Modules.MutationForms.Save))
                result.AppendLine(GetNestedSaveInputType());
            if (forms.HasFlag(Modules.MutationForms.Insert) && InsertFileColumns(_table).Count > 0)
                result.AppendLine(GetInsertWithFilesType());
            return result.ToString();
        }

        public string GetTableJoinType()
        {
            return SchemaGenerator.GetOnType(_table);
        }
    }

    /// <summary>Why a column is not a field of a row input type (<c>Insert_&lt;t&gt;</c>, <c>Update_&lt;t&gt;</c>, …).</summary>
    internal enum RowInputExclusion
    {
        /// <summary>The column is a field of the input type.</summary>
        None,
        /// <summary><c>visibility: hidden</c>: not published anywhere in the schema.</summary>
        Hidden,
        /// <summary>A <c>blind-index</c> shadow column: server-derived and never published.</summary>
        BlindIndex,
        /// <summary>An identity column on insert: the database assigns it.</summary>
        Identity,
        /// <summary>A computed column: the database computes it.</summary>
        Computed,
        /// <summary>An unconditional <c>policy-write-deny</c>: no caller may write it.</summary>
        WriteDenied,
        /// <summary>A key column in a set-update fieldset, which never moves the row's identity.</summary>
        Key,
    }
}
