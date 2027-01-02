using GraphQL.Resolvers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using GraphQL;
using System.Data.Common;
using BifrostQL.Core.Schema;

namespace BifrostQL.Core.Resolvers
{
    public interface IDbSchemaResolver : IBifrostResolver, IFieldResolver
    {

    }

    /// <summary>
    /// Resolves <c>_dbSchema</c> PER CALLER: the model is projected through
    /// <see cref="SchemaReadVisibility.Project"/> (a table or column the caller may not
    /// read is absent — the same answer every other catalog gives), each table carries
    /// <c>allowedActions</c> resolved via <see cref="PolicyEvaluator.CanAct(TablePolicy, PolicyAction, AppIdentity)"/>
    /// and narrowed by the database login's own grants (<see cref="IDbTable.LoginGrants"/>), and each
    /// column carries <c>readable</c>/<c>writable</c> via
    /// <see cref="PolicyEvaluator.IsColumnAllowed"/>. The raw metadata bag (which contains
    /// the <c>policy-*</c> rules) is served to admin callers only; another caller gets the
    /// display formats, a table's <c>title</c> and, when it may read the column, the <c>concurrency-token</c> pair an
    /// update must follow. <c>isEditable</c> is
    /// retained for compatibility and means exactly "the table has a key" — it is NOT an
    /// authorization answer; clients must read <c>allowedActions</c> for that.
    /// </summary>
    public class MetaSchemaResolver : IDbSchemaResolver
    {
        private static readonly PolicyEvaluator Evaluator = new();
        // Resolves a column's bucket and limits from its metadata alone, as the _fileUpload
        // resolver's service does (BifrostDispatcher builds it with no host default bucket).
        private static readonly Storage.FileStorageService FileStorage = new();
        private static readonly IDictionary<string, object?> EmptyMetadata =
            new Dictionary<string, object?>();

        private readonly IDbModel _dbModel;
        public MetaSchemaResolver(IDbModel dbModel)
        {
            _dbModel = dbModel;
        }

        public ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
        {
            var tableName = context.GetArgument<string?>("graphQlName");
            var identity = PolicyIdentity.FromUserContext(context.UserContext);
            var isAdmin = Evaluator.IsAdmin(PolicyEvaluator.AdminRoleOf(_dbModel), identity);
            var visible = SchemaReadVisibility.Project(_dbModel, context.UserContext);
            return ValueTask.FromResult<object?>(
                visible
                    .Where(v => tableName == null || v.Table.GraphQlName == tableName)
                    // The columns advertised: readable by the caller AND not `visibility:
                    // hidden`. A hidden column is left out of the generated GraphQL type
                    // (TableSchemaGenerator), so naming it here (in `columns` or as
                    // `labelColumn`) would point the client at a field it cannot select.
                    .Select(v => (v, t: v.Table, listed: v.Columns
                        .Where(c => !c.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                        .ToList()))
                    // A table the caller may read but with no listed column advertises
                    // nothing: `labelColumn` is `String!` on the wire and every consumer
                    // selects it, so listing the table would null the whole `_dbSchema`
                    // result with a non-null violation. Omit it, as SchemaReadVisibility
                    // omits a table the caller may not read at all.
                    .Where(x => x.listed.Count > 0)
                    .Select(x =>
                    {
                        var (v, t, listed) = x;
                        var policy = PolicyConfigCollector.FromTable(t);
                        // Table actions, in the client's canonical order. D7 semantics:
                        // an unlisted action is denied to everyone when the policy lists
                        // any actions at all; the admin bypass covers grant requirements.
                        var allowedActions = new[]
                            {
                                (PolicyAction.Read, "read"),
                                (PolicyAction.Create, "create"),
                                (PolicyAction.Update, "update"),
                                (PolicyAction.Delete, "delete"),
                            }
                            .Where(a => Evaluator.CanAct(policy, a.Item1, identity).Allowed)
                            // The database login's own grants, read at model load: a write
                            // the login lacks is not offered whatever the policy says, so a
                            // SELECT-only login gets a read-only table. Presentation only;
                            // the database still refuses the write.
                            .Where(a => t.LoginGrants.Allows(a.Item1))
                            // An update addresses its row by key: without one it changes nothing
                            // (every view), unless a filtered update names the rows instead.
                            .Where(a => a.Item1 != PolicyAction.Update || t.KeyColumns.Any() || FilteredUpdateConfig.IsEnabled(t))
                            .Select(a => a.Item2)
                            .ToArray();
                        var labelColumnName = t.GetMetadataValue(MetadataKeys.Ui.Label);
                        var labelColumn = t.Columns.FirstOrDefault(c => Equal(c.DbName, labelColumnName));
                        if (labelColumn == null && t.KeyColumns.Any())
                        {
                            var detected = LookupTableDetector.DetectColumnRoles(t).LabelColumn;
                            labelColumn = t.Columns.FirstOrDefault(c => Equal(c.ColumnName, detected));
                        }
                        // No label column, one the caller may not read, or one marked hidden
                        // must not be named back to them: fall back to the first listed key
                        // column (a row is then named by its key), else the first listed column.
                        if (labelColumn == null || !listed.Any(c => c.DbName == labelColumn.DbName))
                            labelColumn = listed.FirstOrDefault(c => c.IsPrimaryKey) ?? listed[0];
                        // A caller whose reads do not return the token column is not told its name.
                        var tokenColumn = t.GetMetadataValue(MetadataKeys.Concurrency.Token);
                        var readsToken = listed.Any(c => Equal(c.DbName, tokenColumn) && IsReadable(policy, c, identity));
                        return new
                        {
                            Schema = t.TableSchema,
                            t.DbName,
                            t.GraphQlName,
                             labelColumn = labelColumn?.GraphQlName,
                            primaryKeys = t.Columns
                                .Where(c => c.IsPrimaryKey == true && v.HasColumn(c.DbName))
                                .Select(pk => pk.GraphQlName),
                            isEditable = t.Columns.Any(c => c.IsPrimaryKey == true),
                            allowedActions,
                             metadata = isAdmin
                                 ? t.Metadata
                                 : t.Metadata
                                     .Where(kv => IsPublicTableKey(kv.Key)
                                         || (readsToken && Equal(kv.Key, MetadataKeys.Concurrency.Token)))
                                     .ToDictionary(kv => kv.Key, kv => kv.Value),
                            columns = listed
                                .Select(c =>
                            {
                                // `readable` is false for a MASKED column: the selection
                                // still succeeds with the value nulled, so the column stays
                                // listed and selectable, but the caller never sees its
                                // values. A denied column whose read disposition is Refuse
                                // (a `policy-read-deny` column by default, or any denied
                                // column with `deny-mode: refuse`, `read-requires` included)
                                // is absent from the projection entirely
                                // (SchemaReadVisibility.VisibleColumns), so it is never
                                // listed here.
                                var readable = IsReadable(policy, c, identity);
                                // A column only the server fills: a value sent for it is refused
                                // or replaced, whatever the policy says of the caller.
                                var isReadOnly = c.IsIdentity || c.IsComputed ||
                                             c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.CreatedOn) ||
                                             c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.CreatedBy) ||
                                             c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.UpdatedOn) ||
                                             c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.UpdatedBy) ||
                                             c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.DeletedOn) ||
                                             c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.DeletedBy);
                                var writable = !isReadOnly &&
                                    Evaluator.IsColumnAllowed(policy, c.DbName, PolicyDirection.Write, identity).Allowed;
                                // Effective declarative validation rules — same derivation the
                                // server-side validator uses, so clients can mirror enforcement.
                                var rules = Modules.Validation.ValidationRules.ForColumn(c);
                                // Schema-captured precision/scale (INFORMATION_SCHEMA or the
                                // SQLite declared type) — the same facts server validation
                                // enforces, so clients mirror exactly what the server refuses.
                                var (numericPrecision, numericScale) = ((double?)rules.NumericPrecision, (double?)rules.NumericScale);
                                // A temporal column with no declared min/max advertises the
                                // ENGINE's storable window (SQL Server datetime >= 1753,
                                // MySQL timestamp 1970–2038) so date pickers bound their
                                // range and the client refuses what the server would.
                                // Declared metadata always wins.
                                var (effectiveMin, effectiveMax) = (rules.Min, rules.Max);
                                if ((effectiveMin is null || effectiveMax is null)
                                    && rules.TemporalKind is not Modules.Validation.TemporalKind.None and not Modules.Validation.TemporalKind.TimeOnly
                                    && _dbModel.TypeMapper.GetTemporalRange(c.EffectiveDataType) is { } window)
                                {
                                    effectiveMin ??= window.Min.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                                    effectiveMax ??= window.Max.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                                }
                                // The accepted values: the same list server validation enforces.
                                // Labels pair with values by position; model load refuses a list
                                // that does not pair (ValidationRules.ParseEnumLabels).
                                var enumValues = rules.EnumValues;
                                var enumLabels = rules.EnumLabels;
                                // A file column's upload limits, as the upload enforces them, for
                                // every caller the column is listed to (the raw `file` pair is
                                // admin-only metadata).
                                var fileLimits = FileStorage.GetEnforcedLimits(t, c, _dbModel);

                                return new
                                {
                                    dbName = c.DbName,
                                    graphQlName = c.GraphQlName,
                                    readable,
                                    writable,
                                    paramType = SchemaGenerator.GetGraphQlTypeName(c.EffectiveDataType, c.IsNullable, _dbModel.TypeMapper),
                                    dbType = c.DeclaredDataType,
                                    isNullable = c.IsNullable,
                                    isPrimaryKey = c.IsPrimaryKey,
                                    isUnique = c.IsUnique,
                                    isIdentity = c.IsIdentity,
                                    isReadOnly,
                                    isCreatedOnColumn = c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.CreatedOn),
                                    isCreatedByColumn = c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.CreatedBy),
                                    isUpdatedOnColumn = c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.UpdatedOn),
                                    isUpdatedByColumn = c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.UpdatedBy),
                                    isDeletedOnColumn = c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.DeletedOn),
                                    isDeletedColumn = c.CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.DeletedBy),
                                    isLargeValue = _dbModel.TypeMapper.IsLargeValue(LargeValueTypeOf(c)),
                                    supportsDateGrain = Schema.AggregateSurface.SupportsDateGrain(c, _dbModel.Dialect),
                                    maxLength = rules.MaxLength,
                                    minLength = rules.MinLength,
                                    lengthUnit = TextLength.WireName(rules.LengthUnit),
                                    min = effectiveMin,
                                    max = effectiveMax,
                                    step = rules.Step,
                                    required = rules.Required,
                                    precision = numericPrecision,
                                    scale = numericScale,
                                    pattern = rules.Pattern,
                                    patternMessage = rules.PatternMessage,
                                    inputType = rules.InputType,
                                    defaultValue = c.GetMetadataValue(MetadataKeys.DataType.Default),
                                    enumValues,
                                    enumLabels,
                                    file = fileLimits is null ? null : new
                                    {
                                        maxSize = (double)fileLimits.MaxSize,
                                        accept = fileLimits.Accept,
                                    },
                                     metadata = isAdmin
                                         ? c.Metadata
                                         : c.Metadata
                                             .Where(kv => IsPublicColumnDisplayKey(kv.Key))
                                             .ToDictionary(kv => kv.Key, kv => kv.Value)
                                };
                            }),
                            // Index columns are translated to GraphQL names so clients
                            // can match them against the columns list / sort enums
                            // directly. An index whose key includes a column the model
                            // does not expose (hidden or filtered) is omitted: a client
                            // cannot sort by a column it cannot see, so a partial
                            // column list would misrepresent the access path.
                            indexes = t.Indexes
                                .Select(ix => new
                                {
                                    name = ix.Name,
                                    isUnique = ix.IsUnique,
                                    isClustered = ix.IsClustered,
                                    isPrimaryKey = ix.IsPrimaryKey,
                                    columns = ix.ColumnNames
                                        .Select(n => v.HasColumn(n)
                                            ? t.Columns.FirstOrDefault(c => Equal(c.DbName, n))?.GraphQlName
                                            : null)
                                        .ToArray(),
                                })
                                .Where(ix => ix.columns.All(c => c != null))
                                .Select(ix => new { ix.name, ix.isUnique, ix.isClustered, ix.isPrimaryKey, columns = ix.columns.Cast<string>().ToArray() }),
                            // An edge naming a table or column the caller cannot see
                            // re-discloses it — publish only edges whose BOTH ends are
                            // visible (same rule as every other catalog).
                            multiJoins = t.MultiLinks.Values
                                .Where(j => SchemaReadVisibility.IsLinkVisible(j, visible))
                                .Select(j => new
                            {
                                name = j.Name,
                                // fieldName is the GraphQL selection field on the source table;
                                // destinationTable remains the target table/type name.
                                fieldName = j.ChildFieldName,
                                relationshipKind = RelationshipKindValue(j.RelationshipKind),
                                onDelete = j.OnDelete,
                                sourceColumnNames = j.ParentIds.Select(p => p.GraphQlName).ToArray(),
                                destinationTable = j.ChildTable.GraphQlName,
                                destinationColumnNames = j.ChildIds.Select(c => c.GraphQlName).ToArray(),
                                // dbJoinSchema declares metadata non-null; a link carries none,
                                // and an omitted field would fail the whole query.
                                metadata = EmptyMetadata,
                                // Polymorphic child links carry a discriminator predicate so
                                // the UI can badge them and skip treating them as plain FKs.
                                isPolymorphic = j.TypePredicate != null,
                                polymorphicTypeColumn = j.TypePredicate?.Column.GraphQlName,
                                polymorphicTypeValue = j.TypePredicate?.Value?.ToString(),
                            }),
                            singleJoins = t.SingleLinks.Values
                                .Where(j => SchemaReadVisibility.IsLinkVisible(j, visible))
                                // A link to a lookup-table enum has no navigation field (the
                                // column is the enum), so listing it would name a field that
                                // does not exist. Same predicate the schema generator skips by.
                                .Where(j => _dbModel.EnumColumns?.IsEnumLink(t, j) != true)
                                .Select(j => new
                            {
                                name = j.Name,
                                // fieldName is the GraphQL selection field on the source table;
                                // destinationTable remains the target table/type name.
                                fieldName = j.ParentFieldName,
                                relationshipKind = RelationshipKindValue(j.RelationshipKind),
                                onDelete = j.OnDelete,
                                sourceColumnNames = j.ChildIds.Select(c => c.GraphQlName).ToArray(),
                                destinationTable = j.ParentTable.GraphQlName,
                                destinationColumnNames = j.ParentIds.Select(p => p.GraphQlName).ToArray(),
                                metadata = EmptyMetadata,
                                // dbJoinSchema backs both join lists, so the discriminator
                                // fields must be projected here too: a field the SDL
                                // declares but the projection omits fails the whole query.
                                isPolymorphic = j.TypePredicate != null,
                                polymorphicTypeColumn = j.TypePredicate?.Column.GraphQlName,
                                polymorphicTypeValue = j.TypePredicate?.Value?.ToString(),
                            }),
                            // Many-to-many bridges. The UI uses the junction's MultiLink for
                            // the rows query and these fields to skip to the target entity:
                            // junctionTargetField is the selection on the junction type that
                            // resolves the target row; hasPayload marks junctions carrying
                            // extra columns the UI can reveal.
                            manyToManyJoins = t.ManyToManyLinks.Values
                                .Where(m => SchemaReadVisibility.IsManyToManyVisible(m, visible))
                                .Select(m => new
                            {
                                name = m.JunctionTable.GraphQlName,
                                targetTable = m.TargetTable.GraphQlName,
                                junctionTable = m.JunctionTable.GraphQlName,
                                // The junction's own link for the target leg; its key may not
                                // be the target's name (a same-named column takes that).
                                junctionTargetField = m.JunctionTable.SingleLinks.Values
                                    .FirstOrDefault(l => ReferenceEquals(l.ParentTable, m.TargetTable)
                                        && string.Equals(l.ChildId.ColumnName, m.JunctionTargetColumn.ColumnName, StringComparison.OrdinalIgnoreCase))
                                    ?.ParentFieldName ?? m.TargetTable.GraphQlName,
                                sourceColumnNames = new[] { m.SourceColumn.GraphQlName },
                                junctionSourceColumnNames = new[] { m.JunctionSourceColumn.GraphQlName },
                                junctionTargetColumnNames = new[] { m.JunctionTargetColumn.GraphQlName },
                                targetColumnNames = new[] { m.TargetColumn.GraphQlName },
                                hasPayload = m.HasPayload,
                            })
                        };
                    })
            );
        }
        ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
        {
            return ResolveAsync(new BifrostFieldContextAdapter(context));
        }

        private static bool IsReadable(TablePolicy policy, ColumnDto column, AppIdentity identity) =>
            Evaluator.IsColumnAllowed(policy, column.DbName, PolicyDirection.Read, identity).Allowed
            && Evaluator.GetReadDisposition(policy, column.DbName, identity) == ReadColumnDisposition.Allow;

        static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.InvariantCultureIgnoreCase);

        /// <summary>
        /// The type <c>isLargeValue</c> is judged on. A binary MAX column (<c>varbinary(max)</c>)
        /// is judged on its declared type, so it is large: a grid leaves it out of its page read
        /// and fetches it on demand (T-06). A text MAX column (<c>nvarchar(max)</c>,
        /// <c>varchar(max)</c>) is judged on its bare name, so it is not: many SQL Server schemas
        /// declare ordinary short text that way, and grids keep it sortable and editable in place.
        /// </summary>
        private static string LargeValueTypeOf(ColumnDto column)
            => DeclaredTypeFacts.BaseTypeName(column.DataType) == "varbinary" ? column.DeclaredDataType : column.DataType;

        // The presentation pairs a non-admin caller gets in table _dbSchema metadata: the
        // display formats the client renders with and the table's title. The caller above adds
        // `concurrency-token` for a caller who may read the column it names. Every other pair is
        // admin-only. A table's `label` is not public: it names the label column, which may be
        // one the caller cannot read; `labelColumn` already publishes the resolved,
        // visibility-checked choice.
        private static bool IsPublicTableKey(string key) =>
            IsDisplayFormatKey(key)
            || string.Equals(key, MetadataKeys.DataType.Title, StringComparison.OrdinalIgnoreCase);

        private static bool IsDisplayFormatKey(string key) =>
            string.Equals(key, MetadataKeys.Ui.DisplayFormat, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, MetadataKeys.Ui.DisplayFormatPreview, StringComparison.OrdinalIgnoreCase);

        // The presentation pairs a non-admin caller gets in column _dbSchema metadata: the
        // display formats plus the column's display `label`, so generated lists, forms and
        // export headers show every caller the same heading. The column itself is already
        // listed to this caller, so its label discloses nothing new.
        private static bool IsPublicColumnDisplayKey(string key) =>
            IsDisplayFormatKey(key)
            || string.Equals(key, MetadataKeys.Ui.Label, StringComparison.OrdinalIgnoreCase);

        private static string RelationshipKindValue(TableLinkRelationshipKind kind) => kind switch
        {
            TableLinkRelationshipKind.ForeignKey => "foreign-key",
            TableLinkRelationshipKind.NameBased => "name-based",
            TableLinkRelationshipKind.Polymorphic => "polymorphic",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown table-link relationship kind."),
        };

    }

    /// <summary>
    /// <c>_grants: [String!]!</c> — the caller's own grant set: the union of roles and
    /// permissions projected by <see cref="PolicyIdentity.FromUserContext(IDictionary{string, object?})"/> (S1), sorted.
    /// The answer a client reads to decide what ITS user may do; it carries no other
    /// caller's grants and no model data.
    /// </summary>
    public sealed class CallerGrantsResolver : IBifrostResolver, IFieldResolver
    {
        public ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
        {
            var grants = PolicyIdentity.FromUserContext(context.UserContext).Grants
                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return ValueTask.FromResult<object?>(grants);
        }

        ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
            => ResolveAsync(new BifrostFieldContextAdapter(context));
    }

    /// <summary>
    /// <c>_maxQueryRows: Int!</c> — the model's row ceiling (<c>max-query-rows</c>, or the
    /// default), the most rows any read returns. A client that pages or groups sizes its
    /// window from it: asking for <c>min(want, ceiling - 1) + 1</c> rows keeps a cap+1
    /// sentinel under the ceiling, so a cut answer is told from a complete one. It is a
    /// server-wide setting, the same for every caller.
    /// </summary>
    public sealed class MaxQueryRowsResolver : IBifrostResolver, IFieldResolver
    {
        private readonly IDbModel _model;

        public MaxQueryRowsResolver(IDbModel model)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
        }

        public ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
            => ValueTask.FromResult<object?>(QueryModel.GqlObjectQuery.MaxQueryRows(_model));

        ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
            => ResolveAsync(new BifrostFieldContextAdapter(context));
    }

    /// <summary>
    /// <c>_policyGrants: [String!]!</c> — the catalogue of every grant name the model's
    /// policy metadata references (E18), sorted and de-duplicated. This is what an app's
    /// profile editor lists; it names grants, never which caller holds them.
    /// </summary>
    public sealed class PolicyGrantCatalogueResolver : IBifrostResolver, IFieldResolver
    {
        private readonly IDbModel _model;

        public PolicyGrantCatalogueResolver(IDbModel model)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
        }

        public ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
            => ValueTask.FromResult<object?>(PolicyConfigCollector.ReferencedGrants(_model));

        ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
            => ResolveAsync(new BifrostFieldContextAdapter(context));
    }
}
