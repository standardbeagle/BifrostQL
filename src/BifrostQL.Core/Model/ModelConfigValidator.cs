using System;
using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Model.AppSchema;
using BifrostQL.Core.Model.Relationships;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Modules.History;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Model
{
    /// <summary>
    /// Fail-fast validation for stringly-typed metadata configs. Runs once, after
    /// the model is fully built (so <c>ColumnLookup</c>/<c>GraphQlLookup</c> and all
    /// applied metadata are available), and aggregates every structural problem into
    /// a single descriptive <see cref="ModelConfigValidationException"/> rather than letting
    /// a typo surface only as a runtime <see cref="BifrostExecutionError"/> on the
    /// first query.
    ///
    /// All parsing reuses the existing collectors/transformers
    /// (<see cref="ComputedColumnConfigCollector"/>, <see cref="StateMachineConfigCollector"/>,
    /// <see cref="AutoFilterTransformer.ParseAlternatives"/>) so validation never re-derives
    /// the string formats and cannot drift from runtime behavior.
    ///
    /// OUT OF SCOPE: provider-registered-in-DI checks. There is no DI container at
    /// model build time, so a <c>computed-plugin</c>/<c>validation-plugin</c> provider
    /// NAME cannot be verified to be registered here — only structural/column validity
    /// is checked.
    /// </summary>
    internal static class ModelConfigValidator
    {
        public static void Validate(IDbModel model)
        {
            var errors = new List<string>();

            // constraint-messages: the runtime parser, per table, plus one owner per constraint.
            errors.AddRange(Resolvers.ConstraintMessages.Validate(model));

            if (model.Metadata != null)
            {
                ValidateMetadataKeyCasing(
                    model.Metadata, MetadataValidator.KnownDatabaseKeys, "database", ":root", errors);
                ValidateUnknownMetadataKeys(
                    model.Metadata, MetadataValidator.KnownDatabaseKeys, "database", ":root", errors);
                var policyDefault = model.GetMetadataValue(MetadataKeys.Policy.Default);
                if (policyDefault is not null && !string.Equals(policyDefault, "allow", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(policyDefault, "deny", StringComparison.OrdinalIgnoreCase))
                    errors.Add($"  :root [{MetadataKeys.Policy.Default}]: value must be 'allow' or 'deny'");
                ValidateMaxQueryRows(model, errors);
                ValidateMutationForms(model, errors);
                try
                {
                    Resolvers.DatabaseErrorMapping.PassthroughCodes(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.Model.DbErrorPassthrough}]: {ex.Message}");
                }
                try
                {
                    Resolvers.DeclaredRefusals.ByPrefix(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.Model.DbRefusal}]: {ex.Message}");
                }
                try
                {
                    Auth.PolicyConfigCollector.ExtraGrants(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.Policy.ExtraGrants}]: {ex.Message}");
                }
                ValidatePrefixGroups(model, errors);
                ValidateRootStorage(model, errors);
                try
                {
                    GenericTableConfig.FromModel(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{GenericTableConfig.MetadataKey}]: {ex.Message}");
                }
                try
                {
                    UserContextFunctionConfig.FromModel(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.Security.UserContextFunction}]: {ex.Message}");
                }
                try
                {
                    Modules.Cdc.OutboxWakeChannel.FromModel(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.Cdc.OutboxWakeChannel}]: {ex.Message}");
                }
                try
                {
                    Schema.SchemaReloadChannel.FromModel(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.Model.SchemaReloadChannel}]: {ex.Message}");
                }
                try
                {
                    Auth.LinkRead.ParsePaths(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.Security.LinkPaths}]: {ex.Message}");
                }
                try
                {
                    Schema.SchemaGenerator.IsRawSqlEnabled(model);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  :root [{MetadataKeys.RawSql.Enabled}]: {ex.Message}");
                }
            }

            ValidateRootStateAudit(model, errors);
            var rootAdminRole = Auth.PolicyConfigCollector.NormalizeAdminRole(
                model.GetMetadataValue(MetadataKeys.Policy.AdminRole));
            foreach (var table in model.Tables)
            {
                ValidateAdminRoleIsModelWide(table, rootAdminRole, errors);
                ValidateComputedColumns(model, table, errors);
                ValidateColumnReference(table, MetadataKeys.Security.TenantFilter, errors);
                ValidateLinkRead(table, errors);
                ValidateColumnReference(table, MetadataKeys.SoftDelete.Column, errors);
                ValidateColumnReference(table, MetadataKeys.SoftDelete.DeletedBy, errors);
                ValidateColumnReference(table, MetadataKeys.Concurrency.Token, errors);
                ValidateSoftDeleteNullability(table, errors);
                ValidateSoftDeleteActor(model, table, errors);
                ValidateAutoFilter(table, errors);
                ValidateStateMachine(model, table, errors);
                ValidateStateAudit(model, table, errors);
                ValidatePolicy(table, model.TypeMapper, errors);
                ValidateWriteScope(model, table, errors);
                ValidateWriteWhen(model, table, errors);
                ValidateFkRequires(model, table, errors);
                ValidateDbRefusalConstraint(table, errors);
                ValidateCdcTokens(table, errors);
                ValidateHistoryTokens(table, errors);
                ValidateFtsColumns(table, errors);
                ValidateEnumTable(table, errors);
                ValidateEnumLabels($"{table.TableSchema}.{table.DbName}", table.GetMetadataValue, errors);
                ValidateRetention(model, table, errors);
                ValidateNumericWriteLimits(table, errors);
                ValidateDeferred(table, errors);
                ValidateApproval(table, errors);
                ValidateFeed(table, errors);
                ValidateStorage(table, errors);

                var tableRef = $"{table.TableSchema}.{table.DbName}";
                ValidateDescription(tableRef, () => MetadataDescriptions.Of(table), errors);
                ValidateMetadataKeyCasing(table.Metadata, MetadataValidator.KnownTableKeys, "table", tableRef, errors);
                ValidateUnknownMetadataKeys(table.Metadata, MetadataValidator.KnownTableKeys, "table", tableRef, errors);

                foreach (var column in table.Columns)
                {
                    var columnRef = $"{tableRef}.{column.ColumnName}";
                    ValidateMetadataKeyCasing(
                        column.Metadata, MetadataValidator.KnownColumnKeys, "column", columnRef, errors);
                    ValidateUnknownMetadataKeys(
                        column.Metadata, MetadataValidator.KnownColumnKeys, "column", columnRef, errors);
                    ValidateAutoPopulate(table, column, errors);
                    ValidateActorPopulator(model, table, column, errors);
                    ValidateCrypto(table, column, errors);
                    ValidateEnumLabels(columnRef, column.GetMetadataValue, errors, column.NativeEnumValues);
                    ValidateColumnRules(table, column, columnRef, errors);
                    ValidateDescription(columnRef, () => MetadataDescriptions.Of(column), errors);
                }
                ValidateBlindIndexesAreSeparate(table, errors);
            }

            // A hidden table is withheld from every surface, but the retention purge still sweeps
            // it (the operation-id store is one), so its retain/ttl is checked like an exposed
            // table's rather than loading and being skipped by every pass.
            foreach (var table in model.HiddenTables)
                ValidateRetention(model, table, errors);

            ValidateEavConfigs(model, errors);
            ValidateCdcOutbox(model, errors);
            ValidateOperationIdStore(model, errors);
            ValidateFileUploadStore(model, errors);
            ValidateCdcSubscription(model, errors);
            ValidateHistoryTargets(model, errors);
            ValidateDeferredStores(model, errors);
            ValidateChat(model, errors);
            ValidateChatConnectors(model, errors);
            ValidatePrometheusMetrics(model, errors);
            ValidateLdap(model, errors);
            ValidateOperations(model, errors);
            ValidateRelationshipMetadata(model, errors);
            ValidateGeneratedNames(model, errors);

            if (errors.Count > 0)
            {
                throw new ModelConfigValidationException(
                    "Invalid BifrostQL metadata configuration:" + Environment.NewLine +
                    string.Join(Environment.NewLine, errors));
            }
        }

        /// <summary>
        /// <c>description</c> on a table or column goes through the parse the chat and MCP tools
        /// read it with (<see cref="MetadataDescriptions"/>): present but blank fails model load.
        /// </summary>
        private static void ValidateDescription(string objectRef, Func<string?> parse, List<string> errors)
        {
            try
            {
                parse();
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  {objectRef} [{MetadataKeys.Ui.Description}]: {ex.Message}");
            }
        }

        /// <summary>
        /// <c>enum-labels</c> pairs with <c>enum-values</c> of the same rule by position, read by
        /// <see cref="Modules.Validation.ValidationRules.ParseEnumLabels"/>, the parse
        /// <c>_dbSchema</c> publishes from: labels with no values, or a count that differs,
        /// fail model load instead of being dropped.
        /// </summary>
        private static void ValidateEnumLabels(string objectRef, Func<string, string?> metadata, List<string> errors,
            IReadOnlyList<string>? nativeValues = null)
        {
            try
            {
                // A native enum column's labels pair with its own values, as ValidationRules reads them.
                Modules.Validation.ValidationRules.ParseEnumLabels(
                    Modules.Validation.ValidationRules.ParseEnumValues(metadata(MetadataKeys.Enum.Values)) ?? nativeValues,
                    metadata(MetadataKeys.Enum.Labels));
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  {objectRef} [{MetadataKeys.Enum.Labels}]: {ex.Message}");
            }
        }

        /// <summary>
        /// The <c>minlength</c>, <c>maxlength</c> and <c>pattern</c> of a column, read by the
        /// functions every write reads them with: an unusable one would load and then fail every
        /// write of the column. A pattern on a column that opts out of server validation is only
        /// published to clients, whose own engine judges it.
        /// </summary>
        private static void ValidateColumnRules(IDbTable table, ColumnDto column, string columnRef, List<string> errors)
        {
            foreach (var key in new[] { MetadataKeys.Validation.MinLength, MetadataKeys.Validation.MaxLength })
            {
                try
                {
                    Modules.Validation.ValidationRules.DeclaredLength(column, key);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  {columnRef} [{key}]: {ex.Message}");
                }
            }

            if (Modules.Validation.ValidationRules.DeclaredPattern(column) is { } pattern
                && Modules.Validation.ExtendedServerValidationTransformer.Enforces(table, column)
                && Modules.Validation.ExtendedServerValidationTransformer.PatternProblem(pattern) is { } problem)
                errors.Add($"  {columnRef} [{MetadataKeys.Validation.Pattern}]: '{pattern}' - {problem}");
        }

        /// <summary>
        /// Two tables that generate the same GraphQL type or root field name (a rollup table
        /// <c>orders_aggregate</c> next to <c>orders</c>, whose aggregate row type has that name)
        /// would fail the schema build with no table named, so model load refuses the pair and
        /// names both. The names come from <see cref="Schema.GeneratedSchemaNames"/>, the same
        /// members and conditions the schema generator uses.
        /// </summary>
        private static void ValidateGeneratedNames(IDbModel model, List<string> errors)
        {
            var historyTargets = Schema.HistorySurface.ResolveTargets(model);
            var owners = new Dictionary<Schema.GeneratedName, IDbTable>();
            var reported = new HashSet<Schema.GeneratedName>();
            foreach (var table in model.Tables)
            {
                foreach (var name in Schema.GeneratedSchemaNames.For(model, table, historyTargets))
                {
                    if (name.Space == Schema.GeneratedNameSpace.Type
                        && Schema.GeneratedSchemaNames.SharedTypes.Contains(name.Name)
                        && reported.Add(name))
                    {
                        errors.Add($"  generated GraphQL type '{name.Name}' of {table.TableSchema}.{table.DbName} " +
                            "is also the name of a type the schema defines once for every table; the schema cannot define " +
                            "it twice. Rename the table.");
                        continue;
                    }
                    if (owners.TryAdd(name, table) || ReferenceEquals(owners[name], table) || !reported.Add(name))
                        continue;
                    var first = owners[name];
                    var space = name.Space switch
                    {
                        Schema.GeneratedNameSpace.Type => "type",
                        Schema.GeneratedNameSpace.QueryField => "query field",
                        Schema.GeneratedNameSpace.MutationField => "mutation field",
                        _ => throw new System.Diagnostics.UnreachableException(name.Space.ToString()),
                    };
                    errors.Add($"  generated GraphQL {space} '{name.Name}' is produced by both " +
                        $"{first.TableSchema}.{first.DbName} and {table.TableSchema}.{table.DbName}; the schema " +
                        "cannot define it twice. Rename one of the tables (or disable the feature that " +
                        "generates the name).");
                }
            }
        }

        /// <summary>
        /// The polymorphic-* keys and the metadata form of many-to-many, read by the strategies'
        /// own parses (<see cref="Relationships.PolymorphicRelationshipStrategy"/>,
        /// <see cref="Relationships.ManyToManyDetectionStrategy"/>). Discovery skips an entry it
        /// cannot resolve; this reports it, so a typo fails model load instead of leaving the
        /// relationship silently absent.
        /// </summary>
        private static void ValidateRelationshipMetadata(IDbModel model, List<string> errors)
        {
            foreach (var table in model.Tables)
            {
                var problems = Relationships.PolymorphicRelationshipStrategy.Parse(model, table).Problems
                    .Concat(Relationships.ManyToManyDetectionStrategy.ParseMetadata(model, table).Problems);
                foreach (var problem in problems)
                    errors.Add(Problem(table, problem.Key, problem.Value, problem.Message));
            }
        }

        /// <summary>
        /// <c>max-query-rows</c>, parsed by <see cref="QueryModel.GqlObjectQuery.MaxQueryRows"/>
        /// (the parse every row read clamps with), must also leave room for a probe page:
        /// <see cref="QueryModel.RowProbeWindow"/> spends one row of the ceiling on the
        /// truncation sentinel, so a ceiling of 1 gives OData and gRPC List an empty page
        /// with no continuation.
        /// </summary>
        private static void ValidateMutationForms(IDbModel model, List<string> errors)
        {
            try
            {
                Modules.MutationFormsConfig.FromModel(model);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  :root [{MetadataKeys.Model.MutationForms}]: {ex.Message}");
            }
        }

        /// <summary>
        /// <c>prefix-groups</c>, read by <see cref="DbModel.ParsePrefixGroups(string, IReadOnlyCollection{IDbTable}, out IReadOnlyList{Relationships.RelationshipMetadataProblem})"/>
        /// (the parse model build links with), reports each entry the build would drop.
        /// </summary>
        private static void ValidatePrefixGroups(IDbModel model, List<string> errors)
        {
            if (model.GetMetadataValue(MetadataKeys.AppSchema.PrefixGroups) is not { Length: > 0 } raw)
                return;
            DbModel.ParsePrefixGroups(raw, model.Tables, out var problems);
            foreach (var problem in problems)
                errors.Add($"  :root [{problem.Key}]: '{problem.Value}' - {problem.Message}");
        }

        private static void ValidateMaxQueryRows(IDbModel model, List<string> errors)
        {
            var raw = model.GetMetadataValue(MetadataKeys.Model.MaxQueryRows);
            if (string.IsNullOrWhiteSpace(raw))
                return;
            try
            {
                if (QueryModel.GqlObjectQuery.MaxQueryRows(model) < QueryModel.RowProbeWindow.MinimumCeiling)
                    errors.Add($"  :root [{MetadataKeys.Model.MaxQueryRows}]: '{raw}' must be at least " +
                        $"{QueryModel.RowProbeWindow.MinimumCeiling}; a paged read spends one row of the ceiling " +
                        "on the truncation sentinel, so a ceiling of 1 returns empty pages.");
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  :root [{MetadataKeys.Model.MaxQueryRows}]: '{raw}': {ex.Message}");
            }
        }

        /// <summary>
        /// The <c>operations</c> / <c>operations-tenant</c> keys, parsed by the same
        /// <see cref="Operations.OperationExposure"/> functions schema build and the resolver use.
        /// Whether each listed name is registered is checked at schema build, where the
        /// registrations are known.
        /// </summary>
        private static void ValidateOperations(IDbModel model, List<string> errors)
        {
            try
            {
                Operations.OperationExposure.ParseExposed(model);
                Operations.OperationExposure.IsTenantRequired(model);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  :root [{MetadataKeys.Operations.Exposed}]: {ex.Message}");
            }
        }

        /// <summary>
        /// The admin role is one model-wide declaration (<c>:root { policy-admin-role }</c>). A
        /// table carrying another value declared its own, which would make a role an
        /// administrator on that table alone — refused, never silently honoured or dropped.
        /// </summary>
        private static void ValidateAdminRoleIsModelWide(IDbTable table, string? rootAdminRole, List<string> errors)
        {
            var tableAdminRole = Auth.PolicyConfigCollector.NormalizeAdminRole(
                table.GetMetadataValue(MetadataKeys.Policy.AdminRole));
            if (!string.Equals(tableAdminRole, rootAdminRole, StringComparison.Ordinal))
                errors.Add($"  {table.TableSchema}.{table.DbName} [{MetadataKeys.Policy.AdminRole}]: the admin role is model-wide; declare it once on :root");
        }

        /// <summary>
        /// The keys that declare computed columns, each read by itself through
        /// <see cref="ComputedColumnConfigCollector.Declared"/>: a problem is reported under the
        /// key it is in, and one bad key does not hide another's problems. The columns the engine
        /// adds (<c>_availableTransitions</c>, <c>_can</c>) are judged with the state machine and
        /// the policy they come from.
        /// </summary>
        private static void ValidateComputedColumns(IDbModel model, IDbTable table, List<string> errors)
        {
            foreach (var key in ComputedColumnConfigCollector.DeclaredKeys)
            {
                IReadOnlyList<ComputedColumnDefinition> definitions;
                try
                {
                    definitions = ComputedColumnConfigCollector.Declared(table, key);
                }
                catch (Exception ex)
                {
                    errors.Add(Problem(table, key, table.GetMetadataValue(key), ex.Message));
                    continue;
                }

                if (key == MetadataKeys.Computed.Sql)
                    ValidateRawSqlColumns(model, table, definitions, errors);

                foreach (var definition in definitions)
                {
                    if (definition.Kind == ComputedColumnKind.Provider
                        && string.IsNullOrWhiteSpace(definition.ExpressionOrProvider))
                        errors.Add(Problem(table, key, definition.Name, "provider name is empty"));

                    foreach (var dependency in definition.Dependencies)
                    {
                        if (!ColumnExists(table, dependency))
                            errors.Add(Problem(table, key, dependency,
                                $"computed column '{definition.Name}' references a column that does not exist"));
                    }
                }
            }
        }

        /// <summary>
        /// <c>computed-sql</c> needs the model's <c>raw-sql: enabled</c> and refuses comments and
        /// statement separators. Both are the runtime's own refusals, which the schema build and
        /// the first read would otherwise raise.
        /// </summary>
        private static void ValidateRawSqlColumns(
            IDbModel model, IDbTable table, IReadOnlyList<ComputedColumnDefinition> definitions, List<string> errors)
        {
            var key = MetadataKeys.Computed.Sql;
            foreach (var definition in definitions)
            {
                if (definition.ControlTokenProblem() is { } problem)
                    errors.Add(Problem(table, key, definition.ExpressionOrProvider, problem));
            }

            try
            {
                if (ComputedColumnConfigCollector.RawSqlProblem(table, model, definitions) is { } problem)
                    errors.Add(Problem(table, key, table.GetMetadataValue(key), problem));
            }
            catch (InvalidOperationException)
            {
                // The raw-sql value itself does not parse; it is reported on :root.
            }
        }

        private static void ValidateColumnReference(IDbTable table, string metadataKey, List<string> errors)
        {
            var column = table.GetMetadataValue(metadataKey);
            if (string.IsNullOrWhiteSpace(column))
                return;

            if (!DbColumnExists(table, column))
                errors.Add(Problem(table, metadataKey, column, "column does not exist"));
        }

        /// <summary>
        /// <c>soft-delete</c> / <c>soft-delete-by</c> columns are used exclusively
        /// via an <c>IS NULL</c> predicate (<c>SoftDeleteFilterTransformer</c>) and
        /// an equality-to-NULL-or-value rewrite on delete/restore. A NOT NULL
        /// column can never satisfy <c>IS NULL</c>, so every query would silently
        /// return zero rows forever — the whole table effectively vanishes with no
        /// error at startup or query time. Boolean-flag soft delete is a distinct,
        /// unsupported feature; fail fast instead of shipping a table that always
        /// reads empty.
        /// </summary>
        private static void ValidateSoftDeleteNullability(IDbTable table, List<string> errors)
        {
            ValidateNullableColumnReference(table, MetadataKeys.SoftDelete.Column, errors);
            ValidateNullableColumnReference(table, MetadataKeys.SoftDelete.DeletedBy, errors);
        }

        /// <summary>
        /// An actor column (<c>soft-delete-by</c>, <c>populate: created-by/updated-by/deleted-by</c>)
        /// is stamped from the claim <c>user-audit-key</c> names. Without that key the stamp
        /// strips the column from every write (<see cref="Modules.AuditMutationTransformer.StampActor"/>),
        /// so the column silently stays NULL or its DB default; refuse the model instead.
        /// </summary>
        private static void ValidateSoftDeleteActor(IDbModel model, IDbTable table, List<string> errors)
        {
            var column = table.GetMetadataValue(MetadataKeys.SoftDelete.DeletedBy);
            if (string.IsNullOrWhiteSpace(column) || Modules.AuditMutationTransformer.HasActorSource(model))
                return;
            errors.Add(Problem(table, MetadataKeys.SoftDelete.DeletedBy, column, MissingActorSource));
        }

        private static void ValidateActorPopulator(IDbModel model, IDbTable table, ColumnDto column, List<string> errors)
        {
            if (!Modules.AuditMutationTransformer.StampsActor(column) || Modules.AuditMutationTransformer.HasActorSource(model))
                return;
            errors.Add(
                $"  {table.TableSchema}.{table.DbName}.{column.ColumnName} [{MetadataKeys.AutoPopulate.Marker}]: " +
                $"'{column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker)}' - {MissingActorSource}");
        }

        private const string MissingActorSource =
            $"the model declares no '{MetadataKeys.Audit.UserKey}', so the actor column would never be " +
            $"stamped. Name the claim that identifies the writer, e.g. ':root {{ {MetadataKeys.Audit.UserKey}: user_id }}'";

        private static void ValidateNullableColumnReference(IDbTable table, string metadataKey, List<string> errors)
        {
            var columnName = table.GetMetadataValue(metadataKey);
            if (string.IsNullOrWhiteSpace(columnName))
                return;

            if (!table.ColumnLookup.TryGetValue(columnName, out var column))
                return; // Already reported by ValidateColumnReference.

            if (!column.IsNullable)
            {
                errors.Add(Problem(table, metadataKey, columnName,
                    $"column '{columnName}' is NOT NULL; soft-delete relies on an IS NULL / NOT NULL predicate " +
                    "and a NOT NULL column can never be soft-deleted or restored, hiding the whole table. " +
                    "Make the column nullable, or do not configure it as a soft-delete column."));
            }
        }

        /// <summary>
        /// Fail-fast validation for <c>eav-*</c> metadata. Partial configuration
        /// (some but not all of the four keys) and dangling/invalid column or
        /// parent-table references previously continued silently — the resulting
        /// EAV wiring either did nothing or threw a confusing runtime error deep in
        /// <c>EavMetaProvider</c> on first query. This mirrors the collector's own
        /// parsing (<see cref="EavConfigCollector"/>) so validation cannot drift
        /// from runtime behavior.
        /// </summary>
        private static void ValidateEavConfigs(IDbModel model, List<string> errors)
        {
            foreach (var table in model.Tables)
            {
                var parent = table.GetMetadataValue(MetadataKeys.Eav.Parent);
                var fk = table.GetMetadataValue(MetadataKeys.Eav.ForeignKey);
                var key = table.GetMetadataValue(MetadataKeys.Eav.Key);
                var value = table.GetMetadataValue(MetadataKeys.Eav.Value);

                var present = new[]
                {
                    (MetadataKeys.Eav.Parent, parent),
                    (MetadataKeys.Eav.ForeignKey, fk),
                    (MetadataKeys.Eav.Key, key),
                    (MetadataKeys.Eav.Value, value),
                }.Where(p => !string.IsNullOrWhiteSpace(p.Item2)).ToArray();

                if (present.Length == 0)
                    continue; // Not an EAV table.

                if (present.Length < 4)
                {
                    var missing = new[] { MetadataKeys.Eav.Parent, MetadataKeys.Eav.ForeignKey, MetadataKeys.Eav.Key, MetadataKeys.Eav.Value }
                        .Except(present.Select(p => p.Item1))
                        .ToArray();
                    errors.Add(Problem(table, present[0].Item1, present[0].Item2,
                        $"partial eav-* configuration; missing {string.Join(", ", missing)} (all four of eav-parent/eav-fk/eav-key/eav-value are required together)"));
                    continue;
                }

                // Same-schema ONLY, matching the runtime resolver (EavConfigCollector): the old
                // cross-schema fallback validated a table the runtime never binds, so an
                // eav-parent that exists only in another schema passed validation green while
                // the EAV surface silently never materialized.
                var parentTable = model.Tables.FirstOrDefault(t =>
                    string.Equals(t.DbName, parent, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.TableSchema, table.TableSchema, StringComparison.OrdinalIgnoreCase));

                if (parentTable == null)
                {
                    var existsElsewhere = model.Tables.Any(t =>
                        string.Equals(t.DbName, parent, StringComparison.OrdinalIgnoreCase));
                    errors.Add(Problem(table, MetadataKeys.Eav.Parent, parent, existsElsewhere
                        ? $"eav-parent does not name a table in schema '{table.TableSchema}' (EAV parents resolve same-schema only; a table with this name exists in another schema but the runtime will not bind it)"
                        : "eav-parent does not name an existing table"));
                    continue;
                }

                if (!DbColumnExists(table, fk!))
                    errors.Add(Problem(table, MetadataKeys.Eav.ForeignKey, fk, "eav-fk column does not exist on the meta table"));

                if (!DbColumnExists(table, key!))
                    errors.Add(Problem(table, MetadataKeys.Eav.Key, key, "eav-key column does not exist on the meta table"));

                if (!DbColumnExists(table, value!))
                    errors.Add(Problem(table, MetadataKeys.Eav.Value, value, "eav-value column does not exist on the meta table"));
            }
        }

        /// <summary>
        /// Cross-checks a metadata dictionary's exact keys against a known-key
        /// allow-list that matches case-insensitively. The metadata dictionaries
        /// built off config sources use the framework-default (case-sensitive)
        /// comparer, so a recognized key typed with the wrong casing (e.g.
        /// <c>Soft-Delete</c> instead of <c>soft-delete</c>) silently fails every
        /// case-sensitive lookup performed by the transformers that read metadata
        /// directly — no "unknown key" warning is produced because this allow-list
        /// check is itself OrdinalIgnoreCase. Fail fast instead.
        /// </summary>
        private static void ValidateMetadataKeyCasing(
            IDictionary<string, object?> metadata,
            HashSet<string> knownKeys,
            string scope,
            string reference,
            List<string> errors)
        {
            foreach (var key in metadata.Keys)
            {
                if (!knownKeys.Contains(key))
                    continue; // Unknown entirely — refused by ValidateUnknownMetadataKeys, not reported twice.

                var canonical = knownKeys.First(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                if (!string.Equals(canonical, key, StringComparison.Ordinal))
                {
                    errors.Add(
                        $"  {reference} [{key}]: recognized {scope} metadata key with incorrect casing " +
                        $"(expected '{canonical}'); the metadata dictionary is case-sensitive, so this key " +
                        "is silently ignored by every module that reads it.");
                }
            }
        }

        // Retired names with a fixed replacement: refused with the rename rather than the typo text.
        // 'audit-user-key' was accepted but never read, so a model carrying it recorded a null
        // actor on every actor stamp, history row and state transition.
        private static readonly Dictionary<string, string> RenamedMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            [MetadataKeys.Audit.LegacyUserKey] = MetadataKeys.Audit.UserKey,
        };

        /// <summary>
        /// Central unknown-key gate: every metadata key that is neither in the built-in
        /// allow-list (<paramref name="knownKeys"/>, matched case-insensitively) nor a
        /// consumer extension key (<see cref="MetadataValidator.ConsumerExtensionPrefix"/>)
        /// is a hard error. Previously an unrecognized key produced only an advisory warning
        /// and then silently no-op'd — the exact failure the module-security audit flagged:
        /// a typo'd security key (e.g. <c>soft-delte</c> for <c>soft-delete</c>) disables the
        /// feature with no error. A deliberate custom key opts out of the gate by carrying the
        /// <c>x-</c> prefix; anything else fails fast at model load. Miscased-but-recognized
        /// keys are contained by the case-insensitive allow-list here and reported separately
        /// by <see cref="ValidateMetadataKeyCasing"/>, so they are not double-reported.
        /// </summary>
        private static void ValidateUnknownMetadataKeys(
            IDictionary<string, object?> metadata,
            HashSet<string> knownKeys,
            string scope,
            string reference,
            List<string> errors)
        {
            foreach (var key in metadata.Keys)
            {
                if (knownKeys.Contains(key))
                    continue; // Recognized (any casing); casing mismatch handled elsewhere.

                if (MetadataValidator.IsConsumerExtensionKey(key))
                    continue; // Intentional consumer extension key — never interpreted.

                if (RenamedMetadataKeys.TryGetValue(key, out var renamedTo))
                {
                    errors.Add($"  {reference} [{key}]: '{key}' was renamed to '{renamedTo}'.");
                    continue;
                }

                errors.Add(
                    $"  {reference} [{key}]: unrecognized {scope} metadata key. Every built-in key is a " +
                    $"fixed name, so this is treated as a typo that would silently do nothing. If it is a " +
                    $"deliberate custom key, prefix it with '{MetadataValidator.ConsumerExtensionPrefix}' " +
                    $"(e.g. '{MetadataValidator.ConsumerExtensionPrefix}{key}').");
            }
        }

        /// <summary>
        /// Fail-fast validation for a table's full-text search opt-in (<c>search</c> /
        /// <c>search-language</c>). A <c>search</c> list naming a missing or non-string
        /// column would surface the <c>_search</c> operator on a table whose match target
        /// is meaningless (or empty), with no error until the per-dialect lowering ran on
        /// the first query. Reuses <see cref="Modules.Fts.FtsConfig.FromTable"/> so
        /// validation cannot drift from the runtime parse.
        /// </summary>
        /// <summary>
        /// <c>link-read</c> is parsed by the runtime parser (<see cref="Auth.LinkRead.ColumnFor"/>): a
        /// missing or non-string column, or the key on a tenant- or auto-filtered object, refuses
        /// the model rather than opening a link that reads past the tenant filter.
        /// </summary>
        private static void ValidateLinkRead(IDbTable table, List<string> errors)
        {
            try
            {
                Auth.LinkRead.ColumnFor(table);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(Problem(table, MetadataKeys.Security.LinkRead,
                    table.GetMetadataValue(MetadataKeys.Security.LinkRead), ex.Message));
            }
        }

        private static void ValidateFtsColumns(IDbTable table, List<string> errors)
        {
            try
            {
                Modules.Fts.FtsConfig.FromTable(table);
            }
            catch (Exception ex)
            {
                errors.Add(Problem(table, MetadataKeys.Fts.Search,
                    table.GetMetadataValue(MetadataKeys.Fts.Search), ex.Message));
            }
        }

        /// <summary>
        /// Fail-fast validation for a lookup table's <c>enum</c> value column. An explicit column
        /// that does not exist would otherwise throw only at schema build, with no pointer to
        /// <c>bifrost config-validate</c>. Reuses <see cref="Schema.EnumTableConfig.ResolveValueColumn"/>
        /// so validation cannot drift from the schema build; auto-detection finding no column is
        /// not an error there, so it is not one here.
        /// </summary>
        private static void ValidateEnumTable(IDbTable table, List<string> errors)
        {
            try
            {
                Schema.EnumTableConfig.FromTable(table)?.ResolveValueColumn(table);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(Problem(table, MetadataKeys.Enum.Table,
                    table.GetMetadataValue(MetadataKeys.Enum.Table), ex.Message));
            }
        }

        /// <summary>
        /// <c>storage</c> (table and column) and <c>file</c> (column) values are parsed by the
        /// runtime parsers at load, so a misspelled cap (<c>maxsizee</c>) or a malformed segment
        /// refuses the model instead of failing the first upload.
        /// </summary>
        private static void ValidateStorage(IDbTable table, List<string> errors)
        {
            CheckStorageValue(table.GetMetadataValue(MetadataKeys.Storage.Config),
                reason => errors.Add(Problem(table, MetadataKeys.Storage.Config,
                    table.GetMetadataValue(MetadataKeys.Storage.Config), reason)));
            foreach (var column in table.Columns)
            {
                var storage = column.GetMetadataValue(MetadataKeys.Storage.Config);
                CheckStorageValue(storage, reason => errors.Add(Problem(table, MetadataKeys.Storage.Config,
                    $"{column.ColumnName}: {storage}", reason)));
                var pointerInput = column.GetMetadataValue(MetadataKeys.FileStorage.PointerInput);
                if (pointerInput is not null
                    && !column.CompareMetadata(MetadataKeys.FileStorage.PointerInput, MetadataKeys.FileStorage.PointerInputCaller))
                    errors.Add(Problem(table, MetadataKeys.FileStorage.PointerInput, $"{column.ColumnName}: {pointerInput}",
                        $"the only value is '{MetadataKeys.FileStorage.PointerInputCaller}'"));
                var file = column.GetMetadataValue(MetadataKeys.FileStorage.File);
                if (string.IsNullOrWhiteSpace(file))
                    continue;
                try
                {
                    FileColumnConfig.FromMetadata(file);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(Problem(table, MetadataKeys.FileStorage.File, $"{column.ColumnName}: {file}", ex.Message));
                }
            }
        }

        private static void ValidateRootStorage(IDbModel model, List<string> errors)
        {
            var raw = model.GetMetadataValue(MetadataKeys.Storage.Config);
            CheckStorageValue(raw, reason => errors.Add($"  :root [{MetadataKeys.Storage.Config}]: '{raw}': {reason}"));
        }

        private static void CheckStorageValue(string? raw, Action<string> report)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            try
            {
                if (StorageBucketConfig.FromMetadata(raw) is null)
                    report("a storage value must name a bucket ('bucket:<name>')");
            }
            catch (InvalidOperationException ex)
            {
                report(ex.Message);
            }
        }

        /// <summary>
        /// Fail-fast validation for a table's data-retention opt-in (<c>retain</c> / <c>ttl</c>).
        /// A malformed duration, a <c>retain</c> without a <c>soft-delete</c> anchor, a <c>ttl</c>
        /// without its explicit <c>after &lt;column&gt;</c> anchor, or an anchor column that does not
        /// exist or is not a timestamp would otherwise leave a table that reads as retention-managed
        /// in config either purging nothing (a silent compliance gap) or built to purge the wrong
        /// rows — invisible until the scheduler slice runs. Reuses
        /// <see cref="Modules.Retention.RetentionConfig.FromTable"/> so validation cannot drift from
        /// the runtime parse.
        /// </summary>
        private static void ValidateRetention(IDbModel model, IDbTable table, List<string> errors)
        {
            Modules.Retention.RetentionConfig config;
            try
            {
                config = Modules.Retention.RetentionConfig.FromTable(table);
            }
            catch (Exception ex)
            {
                // Attribute to the key the message names, which is the one the parse refused.
                var key = RetentionKeys.Where(k => table.GetMetadataValue(k) is not null)
                    .OrderByDescending(k => ex.Message.StartsWith($"'{k}'", StringComparison.Ordinal))
                    .First();
                errors.Add(Problem(table, key, table.GetMetadataValue(key), ex.Message));
                return;
            }

            if (!config.HasRetention)
                return;

            // The engine addresses rows by primary key (RetentionPurgeEngine.ReadExpiredKeysAsync),
            // so a keyless table would load and then fail every sweep.
            if (!table.KeyColumns.Any())
            {
                var key = config.PurgesSoftDeleted ? MetadataKeys.Retention.Retain
                    : config.ExpiresLiveRows ? MetadataKeys.Retention.Ttl
                    : MetadataKeys.Retention.ClearAfter;
                errors.Add(Problem(table, key, table.GetMetadataValue(key),
                    "a retention purge deletes or clears rows by primary key, and this table has none"));
            }

            // Bare 'timestamp' is a date-time on MySQL and SQLite but rowversion (an opaque
            // binary counter) on SQL Server: comparing it to a cutoff instant never matches.
            foreach (var (key, anchor) in new[]
            {
                (MetadataKeys.Retention.Retain, config.RetainAnchorColumn),
                (MetadataKeys.Retention.Ttl, config.TtlAnchorColumn),
                (MetadataKeys.Retention.ClearAfter, config.ClearAnchorColumn),
            })
            {
                if (anchor is null || !table.ColumnLookup.TryGetValue(anchor, out var column)
                    || !model.TypeMapper.IsRowVersion(column.DataType))
                    continue;
                errors.Add(Problem(table, key, table.GetMetadataValue(key),
                    $"anchors on column '{column.ColumnName}' of type '{column.DataType}', which on this database is a " +
                    "row-version counter, not a point in time; a retention anchor must be a date-time column"));
            }

            // retain purges through the pipeline's hard-delete route, which is refused on a table
            // that names no hard-delete role (MutationTransformerBase.GetHardDeleteDenial), so the
            // table would load and never purge anything.
            if (config.PurgesSoftDeleted
                && string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.SoftDelete.HardDeleteRole)))
            {
                errors.Add(Problem(table, MetadataKeys.Retention.Retain, table.GetMetadataValue(MetadataKeys.Retention.Retain),
                    $"requires '{MetadataKeys.SoftDelete.HardDeleteRole}': retain hard-deletes soft-deleted rows, and " +
                    "hard delete is refused on a table that names no hard-delete role, so nothing would ever be purged"));
            }

            if (config.ClearsFields)
                ValidateClearColumns(model, table, config, errors);

            // An approved delete is replayed as a plain one, which finds no live row to soft-delete.
            bool requiresApproval;
            try { requiresApproval = ApprovalConfig.FromTable(table).RequiresApproval; }
            catch (InvalidOperationException) { return; } // Reported by the approval validation.
            if (requiresApproval && config.PurgesSoftDeleted)
                errors.Add(Problem(table, MetadataKeys.Retention.Retain, table.GetMetadataValue(MetadataKeys.Retention.Retain),
                    $"cannot be combined with '{MetadataKeys.Approval.Marker}': an approved delete is a soft delete, and " +
                    "the rows retain purges are already soft-deleted, so nothing would ever be purged"));
            // The queue would hold the values the clear removes, and nothing would clear them there.
            if (requiresApproval && config.ClearsFields)
                errors.Add(Problem(table, MetadataKeys.Retention.ClearAfter, table.GetMetadataValue(MetadataKeys.Retention.ClearAfter),
                    $"cannot be combined with '{MetadataKeys.Approval.Marker}': a clear does not wait for an approver, and the " +
                    "pending changes of the row would keep the values it removes"));
        }

        private static readonly string[] RetentionKeys =
        {
            MetadataKeys.Retention.Retain, MetadataKeys.Retention.Ttl,
            MetadataKeys.Retention.ClearAfter, MetadataKeys.Retention.ClearColumns,
        };

        /// <summary>
        /// <c>clear-columns</c> against the rest of the model. What the column alone decides
        /// <see cref="Modules.Retention.RetentionConfig.FromTable"/> has refused already; here go a key,
        /// a column that must be unique, and a column another rule reads: an emptied tenant, state or
        /// scope column would change who reaches the row.
        /// </summary>
        private static void ValidateClearColumns(
            IDbModel model, IDbTable table, Modules.Retention.RetentionConfig config, List<string> errors)
        {
            void Refuse(string column, string reason)
                => errors.Add(Problem(table, MetadataKeys.Retention.ClearColumns, column, reason));

            var readBy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (column, key) in ColumnsRulesRead(model, table))
                readBy.TryAdd(column, key);
            var blindIndexes = BlindIndexColumns.TargetsOf(table);

            // The declared keys as well as the links: a hidden table has no links, and a link to one is withheld.
            var declaredKeys = model is DbModel loaded ? loaded.ForeignKeys : Array.Empty<DbForeignKey>();
            bool Names(string schema, string name, IReadOnlyList<string> columns, string column)
                => string.Equals(schema, table.TableSchema, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(name, table.DbName, StringComparison.OrdinalIgnoreCase)
                   && columns.Contains(column, StringComparer.OrdinalIgnoreCase);

            foreach (var name in config.ClearColumns)
            {
                var column = table.ColumnLookup[name];
                if (table.SingleLinks.Values.Any(link => link.ChildIds.Contains(column))
                    || declaredKeys.Any(key => Names(key.ChildTableSchema, key.ChildTableName, key.ChildColumnNames, name)))
                    Refuse(name, "the column is part of a foreign key; the row keeps what it refers to");
                else if (table.MultiLinks.Values.Any(link => link.ParentIds.Contains(column))
                    || declaredKeys.Any(key => Names(key.ParentTableSchema, key.ParentTableName, key.ParentColumnNames, name)))
                    Refuse(name, "a foreign key of another table refers to the column");
                else if (blindIndexes.Contains(name))
                    Refuse(name, $"the column is a '{MetadataKeys.Crypto.BlindIndex}' and is cleared with its encrypted column; name that one");
                else if (readBy.TryGetValue(name, out var key))
                    Refuse(name, $"'{key}' reads the column, so emptying it would change what that rule decides");
                else
                    RefuseUnclearable(column, name);

                // Cleared together, so both must be able to hold the cleared value.
                if (column.GetMetadataValue(MetadataKeys.Crypto.BlindIndex) is { } indexName
                    && table.ColumnLookup.TryGetValue(indexName.Trim(), out var index))
                {
                    if (!index.IsNullable && !DeclaredTypeFacts.IsCharacterType(index.DataType))
                        Refuse(name, $"its blind index '{index.ColumnName}' is NOT NULL and of type '{index.DataType}', so it cannot be cleared with it");
                    else
                        RefuseUnclearable(index, name);
                }
            }

            // The clear has no caller, so it stamps these with null.
            if (Modules.AuditMutationTransformer.HasActorSource(model))
                foreach (var stamped in table.Columns.Where(c => !c.IsNullable && c.CompareMetadata(
                             MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.UpdatedBy)))
                    Refuse(stamped.ColumnName,
                        $"the '{MetadataKeys.AutoPopulate.UpdatedBy}' column is NOT NULL, and a clear is an update that no user makes, " +
                        "so every clear would fail; make the column nullable");

            RefuseCollidingColumns(table, config, Refuse);

            // An enum has no empty member.
            void RefuseUnclearable(ColumnDto column, string named)
            {
                if (column.IsNullable)
                    return;
                if (!model.TypeMapper.IsComparableText(column.DataType))
                    Refuse(named, $"column '{column.ColumnName}' is NOT NULL and of type '{column.DataType}', which the database cannot compare to empty text, " +
                        "so a cleared row could not be told from one that holds a value; change its type to 'nvarchar(max)' or make it nullable");
                else if (!string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Enum.Values)))
                    Refuse(named, $"column '{column.ColumnName}' is NOT NULL and takes only its '{MetadataKeys.Enum.Values}', and empty text is none of them");
            }
        }

        /// <summary>
        /// Refuses the columns that a unique index lets one row only hold cleared: the clear of every further row
        /// would fail. Empty text always collides with empty text, and null with null in
        /// <see cref="DbIndex.NullCollidesIn"/>; one null that does not collide sets the rows apart. So does the
        /// primary key. An index over an expression is not in the model and not judged.
        /// </summary>
        private static void RefuseCollidingColumns(IDbTable table, Modules.Retention.RetentionConfig config, Action<string, string> refuse)
        {
            // A blind index is cleared with its column, which is the one the configuration names.
            var named = config.ClearColumns
                .SelectMany(name => Modules.Retention.FieldClear.ValuesOf(table, new[] { name }).Keys.Select(cleared => (Cleared: cleared, Name: name)))
                .ToLookup(pair => pair.Cleared, pair => pair.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var index in table.Indexes.Where(i => i.IsUnique))
            {
                var cleared = index.ColumnNames.Where(named.Contains).Select(name => table.ColumnLookup[name]).ToList();
                bool NullCollides(ColumnDto column) => index.NullCollidesIn.Contains(column.ColumnName, StringComparer.OrdinalIgnoreCase);
                if (cleared.Count == 0 || cleared.Any(column => column.IsNullable && !NullCollides(column))
                    || table.KeyColumns.All(key => index.ColumnNames.Contains(key.ColumnName, StringComparer.OrdinalIgnoreCase)))
                    continue;

                var others = index.ColumnNames.Except(cleared.Select(column => column.ColumnName), StringComparer.OrdinalIgnoreCase).ToList();
                var column = cleared[0];
                var advice = new[]
                {
                    column.IsNullable ? null : $"make '{column.ColumnName}' nullable",
                    NullCollides(column)
                        ? $"replace the index with a unique index that leaves out the rows where '{column.ColumnName}' is null (WHERE {column.ColumnName} IS NOT NULL)"
                        : null,
                };
                refuse(named[column.ColumnName].First(),
                    $"column '{column.ColumnName}' must be unique{(others.Count == 0 ? "" : $" together with '{string.Join("', '", others)}'")} " +
                    $"(index '{index.Name}'), so only one row{(others.Count == 0 ? "" : " of each such group")} could hold {(column.IsNullable ? "null" : "empty text")}; " +
                    string.Join(" and ", advice.OfType<string>()));
            }

            // A unique index over some of the rows is known by its columns only.
            foreach (var column in named.Select(pair => table.ColumnLookup[pair.Key]).Where(column => !column.IsNullable && column.IsUnique
                         && !table.Indexes.Any(i => i.IsUnique && i.ColumnNames.Contains(column.ColumnName, StringComparer.OrdinalIgnoreCase))))
                refuse(named[column.ColumnName].First(),
                    $"column '{column.ColumnName}' is NOT NULL and must be unique, so only one row could hold empty text; make it nullable");
        }

        /// <summary>
        /// The columns of <paramref name="table"/> that another rule reads from the stored row, each with
        /// the key that names it, asked through the rule's own parse. A malformed rule yields nothing
        /// here; its own validation reports it.
        /// </summary>
        private static IEnumerable<(string Column, string Key)> ColumnsRulesRead(IDbModel model, IDbTable table)
        {
            foreach (var key in new[]
            {
                MetadataKeys.Security.TenantFilter, MetadataKeys.SoftDelete.Column, MetadataKeys.SoftDelete.DeletedBy,
                MetadataKeys.Concurrency.Token, MetadataKeys.Policy.SelfColumn,
                MetadataKeys.Relationships.PolymorphicTypeCol, MetadataKeys.Relationships.PolymorphicIdCol,
                MetadataKeys.Eav.ForeignKey, MetadataKeys.Eav.Key,
                MetadataKeys.Chat.ConversationFk, MetadataKeys.Chat.Role, MetadataKeys.Chat.CreatedAt,
                MetadataKeys.Feed.Timestamp, MetadataKeys.Security.LinkRead,
            })
                if (table.GetMetadataValue(key) is { } value && !string.IsNullOrWhiteSpace(value))
                    yield return (value.Trim(), key);

            foreach (var stamped in table.Columns.Where(c => !string.IsNullOrWhiteSpace(c.GetMetadataValue(MetadataKeys.AutoPopulate.Marker))))
                yield return (stamped.ColumnName, MetadataKeys.AutoPopulate.Marker);

            var retention = Modules.Retention.RetentionConfig.FromTable(table);
            if (retention.TtlAnchorColumn is { } ttlAnchor)
                yield return (ttlAnchor, MetadataKeys.Retention.Ttl);

            foreach (var rule in new (string Key, Func<IEnumerable<string>> Columns)[]
            {
                (MetadataKeys.Security.AutoFilter, () => table.GetMetadataValue(MetadataKeys.Security.AutoFilter) is { } raw && !string.IsNullOrWhiteSpace(raw)
                    ? AutoFilterTransformer.ParseAlternatives(raw, $"{table.TableSchema}.{table.DbName}").SelectMany(a => a).Select(m => m.Column)
                    : Array.Empty<string>()),
                (MetadataKeys.Policy.RowScope, () => Auth.RowScopeCompiler.TryParse(table.GetMetadataValue(MetadataKeys.Policy.RowScope), out var term)
                    ? new[] { term.Column } : Array.Empty<string>()),
                (MetadataKeys.Policy.WriteScope, () => model.Tables.Concat(model.HiddenTables).Where(Auth.WriteScope.AppliesTo)
                    .SelectMany(scoped => Auth.WriteScope.Resolve(model, scoped).SelectMany(term =>
                        (ReferenceEquals(scoped, table) ? new[] { term.Column } : Array.Empty<ColumnDto>())
                        .Concat(ReferenceEquals(term.MemberTable, table) ? new[] { term.MemberColumn, term.FilterColumn, term.FlagColumn } : Array.Empty<ColumnDto?>())))
                    .OfType<ColumnDto>().Select(column => column.ColumnName)),
                (MetadataKeys.Policy.WriteWhen, () => Auth.WriteWhen.For(model, table)?.Condition.Select(term => term.Column.ColumnName) ?? Array.Empty<string>()),
                (MetadataKeys.StateMachine.StateColumn, () => StateMachineConfigCollector.FromTable(table) is { } machine
                    ? machine.ActorRecords.Select(record => record.Column)
                        .Concat(machine.Transitions.SelectMany(transition => transition.DistinctActorColumns))
                        .Prepend(machine.StateColumn)
                    : Array.Empty<string>()),
            })
            {
                IReadOnlyList<string> columns;
                try { columns = rule.Columns().ToList(); }
                catch (InvalidOperationException) { continue; }
                catch (BifrostExecutionError) { continue; }
                foreach (var column in columns)
                    yield return (column, rule.Key);
            }
        }

        /// <summary>
        /// Fail-fast validation for the numeric write-path limits
        /// (<c>batch-max-size</c> / <c>bulk-batch-threshold</c> /
        /// <c>filtered-update-max-affected</c>). These are operator-facing caps parsed
        /// per request; a typo would otherwise surface as an error on the first
        /// mutation instead of failing model load. Reuses the runtime parsers
        /// (<see cref="BatchMutationPipeline.GetMaxBatchSize"/> et al.) so validation
        /// cannot drift from runtime behavior — note the runtime backstop throws
        /// <see cref="BifrostExecutionError"/>, whose message names the offending key.
        /// </summary>
        private static void ValidateNumericWriteLimits(IDbTable table, List<string> errors)
        {
            foreach (var (key, parse) in new (string Key, Func<IDbTable, int> Parse)[]
            {
                (MetadataKeys.Batch.MaxSize, BatchMutationPipeline.GetMaxBatchSize),
                (MetadataKeys.Batch.BulkThreshold, Resolvers.BulkBatch.BulkBatchPlanBuilder.GetBulkThreshold),
                (MetadataKeys.FilteredUpdate.MaxAffected, Modules.FilteredUpdateConfig.MaxAffected),
            })
            {
                if (string.IsNullOrWhiteSpace(table.GetMetadataValue(key)))
                    continue; // Absent means the runtime default applies — nothing to validate.

                try
                {
                    parse(table);
                }
                catch (Exception ex)
                {
                    errors.Add(Problem(table, key, table.GetMetadataValue(key), ex.Message));
                }
            }

            // batch-duplicate-policy is read on the first batch that repeats a key; parse it here
            // so a typo fails load instead of that batch.
            if (!string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Batch.DuplicatePolicy)))
            {
                try
                {
                    BatchDuplicateNormalizer.ResolvePolicy(table);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(Problem(table, MetadataKeys.Batch.DuplicatePolicy,
                        table.GetMetadataValue(MetadataKeys.Batch.DuplicatePolicy), ex.Message));
                }
            }
        }

        /// <summary>
        /// A deferred reversal relies on an optimistic token to avoid undoing over a newer
        /// write, and on temporal history to preserve the original audit trail. Neither may
        /// be inferred or defaulted: a marked table missing either prerequisite is invalid.
        /// </summary>
        private static void ValidateDeferred(IDbTable table, List<string> errors)
        {
            DeferredConfig config;
            try
            {
                config = DeferredConfig.FromTable(table);
            }
            catch (Exception ex)
            {
                errors.Add(Problem(table, MetadataKeys.Deferred.Deferrable,
                    table.GetMetadataValue(MetadataKeys.Deferred.Deferrable), ex.Message));
                return;
            }

            if (!config.IsDeferrable)
                return;

            if (string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Concurrency.Token)))
            {
                errors.Add(Problem(table, MetadataKeys.Deferred.Deferrable,
                    table.GetMetadataValue(MetadataKeys.Deferred.Deferrable),
                    $"requires '{MetadataKeys.Concurrency.Token}' so a reversal cannot overwrite a newer change"));
            }

            if (string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.History.Enabled)))
            {
                errors.Add(Problem(table, MetadataKeys.Deferred.Deferrable,
                    table.GetMetadataValue(MetadataKeys.Deferred.Deferrable),
                    $"requires '{MetadataKeys.History.Enabled}' so the applied change remains auditable"));
                return;
            }

            try
            {
                var history = HistoryConfig.FromTable(table);
                if (!history.TracksAllColumns)
                {
                    errors.Add(Problem(table, MetadataKeys.Deferred.Deferrable,
                        table.GetMetadataValue(MetadataKeys.Deferred.Deferrable),
                        $"cannot combine with '{MetadataKeys.History.Columns}'; deferred reversal reuses " +
                        "HistoryMutationHook's full before-image to reconstruct the original row."));
                }

                // The reverse delta is reconstructed from the history hook's before-image,
                // which is captured only for operations the history config records. A
                // deferrable table whose history omits update or delete therefore throws
                // "No before-image was captured" on EVERY update/delete at runtime — a
                // load-time misconfiguration, so reject it here.
                if (!history.Records(MutationType.Update) || !history.Records(MutationType.Delete))
                {
                    errors.Add(Problem(table, MetadataKeys.Deferred.Deferrable,
                        table.GetMetadataValue(MetadataKeys.Deferred.Deferrable),
                        $"requires '{MetadataKeys.History.Enabled}' to record update and delete " +
                        $"(configured: '{table.GetMetadataValue(MetadataKeys.History.Enabled)}'); " +
                        "the deferred undo path reconstructs reverse deltas from the history " +
                        "before-image, which is captured only for recorded operations."));
                }
            }
            catch (InvalidOperationException)
            {
                // ValidateHistoryTokens reports malformed history metadata.
            }
        }

        private static void ValidateDeferredStores(IDbModel model, List<string> errors)
        {
            var hasDeferrableTable = false;
            foreach (var table in model.Tables)
            {
                try
                {
                    hasDeferrableTable |= DeferredConfig.FromTable(table).IsDeferrable;
                }
                catch (InvalidOperationException)
                {
                    // ValidateDeferred already reports malformed deferred metadata.
                }
            }

            if (!hasDeferrableTable)
                return;

            ValidateDeferredStore(model, MetadataKeys.Deferred.ChangeSet.Table,
                MetadataKeys.Deferred.ChangeSet.Columns, errors);
            ValidateDeferredStore(model, MetadataKeys.Deferred.ChangeSetDelta.Table,
                MetadataKeys.Deferred.ChangeSetDelta.Columns, errors);
        }

        private static void ValidateDeferredStore(
            IDbModel model, string tableName, IReadOnlyList<string> requiredColumns, List<string> errors)
        {
            var table = ModelTableReference.Find(model, tableName);
            if (table is null)
            {
                errors.Add($"Deferred effects require store table '{tableName}', but it was not found in the model.");
                return;
            }

            foreach (var column in requiredColumns.Where(column => !DbColumnExists(table, column)))
                errors.Add($"Deferred store table '{table.TableSchema}.{table.DbName}' is missing required column '{column}'.");
        }

        /// <summary>
        /// Fail-fast validation for a table's approval opt-in (<c>approval</c> /
        /// <c>approver-role</c> / <c>self-approve</c>). An <c>approval</c> declaration with no
        /// <c>approver-role</c> is fail-open (a gate nobody can approve), and a bad
        /// <c>approval</c>/<c>self-approve</c> value would silently mis-gate — each would leave a
        /// table that reads as approval-managed in config either impossible to approve or
        /// ungated, invisible until the write-interception slice runs. Reuses
        /// <see cref="Modules.Approval.ApprovalConfig.FromTable"/> so validation cannot drift
        /// from the runtime parse. The two reviewer keys are also read by an
        /// <c>until-approved</c> hold (<see cref="ValidateDeferred"/> checks them there); on a
        /// table with neither they are refused, since its author believes it is reviewed.
        /// </summary>
        private static void ValidateApproval(IDbTable table, List<string> errors)
        {
            try
            {
                if (ApprovalConfig.FromTable(table).RequiresApproval)
                    return;
            }
            catch (Exception ex)
            {
                errors.Add(Problem(table, MetadataKeys.Approval.Marker,
                    table.GetMetadataValue(MetadataKeys.Approval.Marker), ex.Message));
                return;
            }

            try
            {
                if (DeferredConfig.FromTable(table).EventHold == DeferredEventHold.UntilApproved)
                    return;
            }
            catch (InvalidOperationException)
            {
                return; // Reported by ValidateDeferred.
            }

            foreach (var key in new[] { MetadataKeys.Approval.ApproverRole, MetadataKeys.Approval.SelfApprove })
            {
                var value = table.GetMetadataValue(key);
                if (!string.IsNullOrWhiteSpace(value))
                    errors.Add(Problem(table, key, value,
                        $"set without '{MetadataKeys.Approval.Marker}: {MetadataKeys.Approval.Enabled}', or " +
                        $"'{MetadataKeys.Deferred.HoldEvents}: {MetadataKeys.Deferred.HoldUntilApproved}' on a " +
                        $"'{MetadataKeys.Deferred.Deferrable}' table; nothing on this table waits for an approver, " +
                        "so this key has no effect."));
            }
        }

        private static void ValidateAutoFilter(IDbTable table, List<string> errors)
        {
            var raw = table.GetMetadataValue(MetadataKeys.Security.AutoFilter);
            if (string.IsNullOrWhiteSpace(raw))
                return;

            List<AutoFilterMapping> mappings;
            try
            {
                var alternatives = AutoFilterTransformer.ParseAlternatives(raw, $"{table.TableSchema}.{table.DbName}");
                mappings = alternatives.SelectMany(alternative => alternative).ToList();
                // An insert-only alternative says nothing about the parent the new row names: the
                // write scope, checked in the write's transaction, is what judges that.
                if (alternatives.Any(alternative => alternative.InsertOnly) && !Auth.WriteScope.AppliesTo(table))
                    errors.Add(Problem(table, MetadataKeys.Security.AutoFilter, raw,
                        $"an '{AutoFilterTransformer.InsertOnlyPrefix}' alternative admits a new row under any parent, so the table " +
                        $"also needs a '{MetadataKeys.Policy.WriteScope}' that says which parents the caller may write under, such as " +
                        "'policy-write-scope: project_id in public.project_people(project_id: person_id = {person_id}, manages)'"));
            }
            catch (Exception ex)
            {
                errors.Add(Problem(table, MetadataKeys.Security.AutoFilter, raw, ex.Message));
                return;
            }

            foreach (var mapping in mappings)
            {
                if (!DbColumnExists(table, mapping.Column))
                    errors.Add(Problem(table, MetadataKeys.Security.AutoFilter, mapping.Column, "auto-filter column does not exist"));
            }
        }

        /// <summary>
        /// Reports every <c>deny-mode</c> on the table and its columns that the policy collector's own
        /// parser refuses, under that key; false when there is none.
        /// </summary>
        private static bool ReportDenyModes(IDbTable table, List<string> errors)
        {
            var reported = false;
            Check(table.GetMetadataValue(MetadataKeys.Policy.DenyMode), column: null);
            foreach (var column in table.Columns)
                Check(column.GetMetadataValue(MetadataKeys.Policy.DenyMode), column.ColumnName);
            return reported;

            void Check(string? raw, string? column)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    return;
                try
                {
                    Auth.PolicyConfigCollector.NormalizeDenyMode(raw);
                }
                catch (InvalidOperationException ex)
                {
                    reported = true;
                    errors.Add(Problem(table, MetadataKeys.Policy.DenyMode, column is null ? raw : $"{column}: {raw}", ex.Message));
                }
            }
        }

        /// <summary>
        /// Fail-fast validation for the authorization policy (<c>policy-*</c>). Every
        /// column named in <c>policy-read-deny</c> / <c>policy-write-deny</c> /
        /// <c>policy-row-scope</c> must exist on the table. The evaluator matches deny
        /// lists by string, so a typo'd deny column silently protects NOTHING — an
        /// absent column is never in the deny set, which reads as ALLOW (fail open).
        /// Unrecognized <c>policy-actions</c> tokens are surfaced too (the collector
        /// itself throws on them, for the same fail-open reason).
        /// </summary>
        private static void ValidatePolicy(IDbTable table, ITypeMapper typeMapper, List<string> errors)
        {
            Auth.TablePolicy policy;
            try
            {
                policy = Auth.PolicyConfigCollector.FromTable(table);
            }
            catch (Exception ex)
            {
                if (!ReportDenyModes(table, errors))
                    errors.Add(Problem(table, MetadataKeys.Policy.Actions,
                        table.GetMetadataValue(MetadataKeys.Policy.Actions), ex.Message));
                return;
            }

            // A refusal sentence answers only a write-requires refusal, so one on a column without
            // the grant would never be said.
            foreach (var column in table.Columns)
            {
                var message = column.GetMetadataValue(MetadataKeys.Policy.WriteRequiresMessage);
                if (message is null)
                    continue;
                if (string.IsNullOrWhiteSpace(message))
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteRequiresMessage, column.ColumnName,
                        "the sentence is empty"));
                else if (column.GetMetadataValue(MetadataKeys.Policy.WriteRequires) is null)
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteRequiresMessage, column.ColumnName,
                        $"the column has no '{MetadataKeys.Policy.WriteRequires}' for the sentence to answer"));
            }

            if (!policy.HasPolicy)
                return;

            foreach (var column in policy.ReadDenyColumns)
            {
                if (policy.ReadRequires.ContainsKey(column))
                    errors.Add(Problem(table, MetadataKeys.Policy.ReadDeny, column,
                        "policy-read-deny overlaps read-requires for this column; remove one key"));
                if (!DbColumnExists(table, column))
                    errors.Add(Problem(table, MetadataKeys.Policy.ReadDeny, column,
                        "policy-read-deny names a column that does not exist; a non-existent deny column protects nothing (the evaluator matches by name, so absent = ALLOW = fail open)"));
            }

            foreach (var column in table.Columns)
            {
                var writableRaw = column.GetMetadataValue(MetadataKeys.Policy.WritableValues);
                if (writableRaw is not null && string.IsNullOrWhiteSpace(writableRaw))
                    errors.Add(Problem(table, MetadataKeys.Policy.WritableValues, writableRaw,
                        "value must contain at least one literal"));
            }

            // Every literal must coerce to its column's type now; otherwise the model
            // loads and the allow-list throws on every write of that column.
            foreach (var (column, literals) in policy.WritableValues)
            {
                if (!table.ColumnLookup.TryGetValue(column, out var columnDto))
                    continue;
                foreach (var literal in literals)
                {
                    if (!Auth.ContextValueCoercer.IsCoercible(typeMapper, literal, columnDto))
                        errors.Add(Problem(table, MetadataKeys.Policy.WritableValues, literal,
                            $"writable-values literal cannot be coerced to column '{columnDto.DbName}' ({columnDto.DataType})"));
                }
            }

            foreach (var column in policy.WriteDenyColumns)
            {
                if (!DbColumnExists(table, column))
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteDeny, column,
                        "policy-write-deny names a column that does not exist; a non-existent deny column protects nothing (absent = ALLOW = fail open)"));
            }

            foreach (var column in policy.SelfDenyColumns)
            {
                if (!DbColumnExists(table, column))
                    errors.Add(Problem(table, MetadataKeys.Policy.SelfDeny, column,
                        "policy-self-deny names a column that does not exist on the table"));
            }

            if (policy.SelfDenyColumns.Count > 0 && !DbColumnExists(table, policy.SelfColumn))
                errors.Add(Problem(table, MetadataKeys.Policy.SelfColumn, policy.SelfColumn,
                    "policy-self-column names a column that does not exist on the table"));

            // Split by RowScopeCompiler.TryParse, the grammar the request-time filter compiles:
            // a shape it refuses would load here and then refuse every read and write.
            if (policy.RowScopeExpression is { } rowScope)
            {
                if (!Auth.RowScopeCompiler.TryParse(rowScope, out var term))
                    errors.Add(Problem(table, MetadataKeys.Policy.RowScope, rowScope,
                        "policy-row-scope must have the form 'column = {context-key}'; the row-scope filter " +
                        "refuses any other shape on every request to the table"));
                else if (!DbColumnExists(table, term.Column))
                    errors.Add(Problem(table, MetadataKeys.Policy.RowScope, term.Column,
                        "policy-row-scope references a column that does not exist on the table"));
            }

            if (table.GetMetadataValue(MetadataKeys.Policy.RowScopeExempt) is { } raw &&
                raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is var grants &&
                grants.Length == 0)
                errors.Add(Problem(table, MetadataKeys.Policy.RowScopeExempt, raw,
                    "policy-row-scope-exempt must contain comma-separated grant names"));
        }

        /// <summary>
        /// <c>policy-write-scope</c> parsed and resolved by the write path's own functions
        /// (<see cref="Auth.WriteScope.Resolve"/>): a malformed term, or a table or column the model
        /// does not have, would otherwise load and then refuse every write to the table. An exempt
        /// list with no grant in it, or an exempt list with no scope, is refused too.
        /// </summary>
        private static void ValidateWriteScope(IDbModel model, IDbTable table, List<string> errors)
        {
            var raw = table.GetMetadataValue(MetadataKeys.Policy.WriteScope);
            var exempt = table.GetMetadataValue(MetadataKeys.Policy.WriteScopeExempt);
            if (raw is not null)
            {
                try
                {
                    Auth.WriteScope.Resolve(model, table);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteScope, raw, ex.Message));
                }
            }
            if (exempt is not null)
            {
                if (Auth.PolicyConfigCollector.SplitList(exempt).Count() == 0)
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteScopeExempt, exempt,
                        "policy-write-scope-exempt must contain comma-separated grant names"));
                else if (string.IsNullOrWhiteSpace(raw))
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteScopeExempt, exempt,
                        "policy-write-scope-exempt has no policy-write-scope on the table to exempt from"));
            }

            // The sentence answers only a row-scope refusal, so one on a table with no row scope
            // to refuse would never be said.
            var message = table.GetMetadataValue(MetadataKeys.Policy.WriteScopeMessage);
            if (message is not null)
            {
                if (string.IsNullOrWhiteSpace(message))
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteScopeMessage, message, "the sentence is empty"));
                else if (string.IsNullOrWhiteSpace(raw)
                         && string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Security.AutoFilter)))
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteScopeMessage, message,
                        $"the table has no '{MetadataKeys.Security.AutoFilter}' or '{MetadataKeys.Policy.WriteScope}' for the sentence to answer"));
            }
        }

        /// <summary>
        /// <c>policy-write-when</c> read by the write path's own function
        /// (<see cref="Auth.WriteWhen.For"/>): a malformed term, an unknown column, a value the
        /// column cannot hold, a missing or built-in code, or an unknown action refuses load. A
        /// code or an action list with no condition is refused too: it reads as protection and
        /// protects nothing.
        /// </summary>
        private static void ValidateWriteWhen(IDbModel model, IDbTable table, List<string> errors)
        {
            var raw = table.GetMetadataValue(MetadataKeys.Policy.WriteWhen);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    Auth.WriteWhen.For(model, table);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(Problem(table, MetadataKeys.Policy.WriteWhen, raw, ex.Message));
                }
                return;
            }
            if (raw is not null)
                errors.Add(Problem(table, MetadataKeys.Policy.WriteWhen, raw, "the condition is empty"));
            foreach (var key in new[] { MetadataKeys.Policy.WriteWhenCode, MetadataKeys.Policy.WriteWhenActions })
                if (table.GetMetadataValue(key) is { } value)
                    errors.Add(Problem(table, key, value, $"the table has no '{MetadataKeys.Policy.WriteWhen}'"));
        }

        /// <summary><c>db-refusal-constraint</c> read by the answer's own function (<see cref="Resolvers.DeclaredRefusals.ByConstraint"/>).</summary>
        private static void ValidateDbRefusalConstraint(IDbTable table, List<string> errors)
        {
            try
            {
                Resolvers.DeclaredRefusals.ByConstraint(table);
            }
            catch (InvalidOperationException ex)
            {
                var key = MetadataKeys.Validation.DbRefusalConstraint;
                errors.Add(Problem(table, key, table.GetMetadataValue(key), ex.Message));
            }
        }

        /// <summary>
        /// <c>fk-requires</c> on a column: it must be part of exactly one database foreign key,
        /// which no other column's <c>fk-requires</c> also describes, and its condition and code
        /// are read by the write path's own function (<see cref="Auth.FkRequires.For"/>). A code
        /// with no condition is refused.
        /// </summary>
        private static void ValidateFkRequires(IDbModel model, IDbTable table, List<string> errors)
        {
            foreach (var column in table.Columns)
            {
                var raw = column.GetMetadataValue(MetadataKeys.Policy.FkRequires);
                if (raw is null)
                {
                    if (column.GetMetadataValue(MetadataKeys.Policy.FkRequiresCode) is not null)
                        errors.Add(Problem(table, MetadataKeys.Policy.FkRequiresCode, column.ColumnName,
                            $"the column has no '{MetadataKeys.Policy.FkRequires}'"));
                    continue;
                }

                var links = Auth.FkRequires.ForeignKeysOf(table, column);
                if (links.Count != 1)
                {
                    errors.Add(Problem(table, MetadataKeys.Policy.FkRequires, column.ColumnName, links.Count == 0
                        ? "the column is not part of a database foreign key to a table in the model"
                        : "the column is part of more than one foreign key; declare it on a column only one of them uses"));
                    continue;
                }
                if (Auth.FkRequires.DeclaringColumns(links[0]).Count() > 1)
                {
                    errors.Add(Problem(table, MetadataKeys.Policy.FkRequires, column.ColumnName,
                        "another column of the same foreign key declares it too; declare it once"));
                    continue;
                }
                try
                {
                    Auth.FkRequires.For(model, links[0]);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(Problem(table, MetadataKeys.Policy.FkRequires, column.ColumnName, ex.Message));
                }
            }
        }

        /// <summary>
        /// Fail-fast validation for the audit <c>populate</c> column marker. A value
        /// outside the recognized populator set (e.g. <c>created_on</c> with an
        /// underscore instead of <c>created-on</c>) is silently ignored by
        /// <c>AuditMutationTransformer</c> — the column then never gets stamped and
        /// the audit trail has a permanent hole with no error. Reject it here.
        /// </summary>
        private static void ValidateAutoPopulate(IDbTable table, ColumnDto column, List<string> errors)
        {
            var populate = column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker);
            if (string.IsNullOrWhiteSpace(populate))
                return;

            if (!MetadataKeys.AutoPopulate.IsServerStamped(populate))
                errors.Add(
                    $"  {table.TableSchema}.{table.DbName}.{column.ColumnName} [{MetadataKeys.AutoPopulate.Marker}]: " +
                    $"'{populate}' is not a recognized populator (expected one of " +
                    $"{string.Join(", ", MetadataKeys.AutoPopulate.KnownPopulators.OrderBy(p => p))}, " +
                    $"or {MetadataKeys.AutoPopulate.Host} for a column the host's transformer stamps); " +
                    "the column would silently never be stamped.");
        }

        /// <summary>
        /// Fail-fast validation for a table's Change Data Capture opt-in
        /// (<c>emit-events</c> / <c>event-sink</c> / <c>event-payload</c>). An
        /// unrecognized operation, sink, or payload token is silently dropped by the
        /// parser's callers otherwise — the table would then either never emit or
        /// capture the wrong payload with no error. Reuses <see cref="CdcEventConfig.FromTable"/>
        /// so validation cannot drift from the runtime parse.
        /// </summary>
        private static void ValidateCdcTokens(IDbTable table, List<string> errors)
        {
            try
            {
                CdcEventConfig.FromTable(table);
            }
            catch (Exception ex)
            {
                errors.Add(Problem(table, MetadataKeys.Cdc.EmitEvents,
                    table.GetMetadataValue(MetadataKeys.Cdc.EmitEvents), ex.Message));
            }
        }

        /// <summary>
        /// The keys on <paramref name="table"/> whose engine writes the table with no operation id,
        /// each asked through the feature's runtime parse. A malformed config yields nothing here;
        /// its own validation reports it.
        /// </summary>
        private static IEnumerable<string> EngineWriterKeys(IDbTable table)
        {
            Modules.Retention.RetentionConfig? retention = null;
            try { retention = Modules.Retention.RetentionConfig.FromTable(table); }
            catch (InvalidOperationException) { } // Reported by ValidateRetention.
            if (retention is { PurgesSoftDeleted: true })
                yield return MetadataKeys.Retention.Retain;
            if (retention is { ExpiresLiveRows: true })
                yield return MetadataKeys.Retention.Ttl;
            if (retention is { ClearsFields: true })
                yield return MetadataKeys.Retention.ClearAfter;

            var deferrable = false;
            try { deferrable = DeferredConfig.FromTable(table).IsDeferrable; }
            catch (InvalidOperationException) { } // Reported by ValidateDeferred.
            if (deferrable)
                yield return MetadataKeys.Deferred.Deferrable;

            if (table.Columns.Any(Modules.Crypto.CryptoReEncryptionSweep.IsEncrypted))
                yield return MetadataKeys.Crypto.Encrypt;

            var chatKind = ChatTableKind.None;
            try { chatKind = ChatConfig.FromTable(table).Kind; }
            catch (InvalidOperationException) { } // Reported by ValidateChat.
            if (chatKind == ChatTableKind.Conversations)
                yield return MetadataKeys.Chat.Conversations;
            if (chatKind == ChatTableKind.Messages)
                yield return MetadataKeys.Chat.Messages;
        }

        /// <summary>
        /// Validates operation-id configuration through the runtime's own parse
        /// (<see cref="OperationIdConfig"/>): each table's mode, and, when any table opts in, a
        /// store that exists, is hidden (it holds every tenant's results) and carries the store
        /// columns. A table that also requires approval is refused: its pending write ends in an
        /// error that would roll the pending row back with the operation record. A
        /// <see cref="OperationIdMode.Required"/> table is refused beside a feature whose engine
        /// writes it through the pipeline with no operation id (retention purge, deferred undo,
        /// the key-rotation sweep, the chat store): every such write would be refused. A hidden
        /// table cannot opt in (only <see cref="MetadataKeys.OperationId.None"/> is accepted, so
        /// a wildcard rule can be undone on it): no client can address it, so no write to it
        /// could ever carry an id, and its engine writes bypass the guard. An engine table is hidden by
        /// default, so the mode a wildcard rule gives it is ignored, not refused.
        /// </summary>
        private static void ValidateOperationIdStore(IDbModel model, List<string> errors)
        {
            var optedIn = new List<IDbTable>();
            foreach (var table in model.HiddenTables.Where(t =>
                         EngineTables.AccessOf(model, t) is null or { Kind.IsHiddenStore: true, HiddenByRule: true }))
            {
                // 'none' is how a hidden table leaves a wildcard rule; any other value opts it in.
                OperationIdMode hiddenMode;
                try { hiddenMode = OperationIdConfig.ModeOf(table); }
                catch (InvalidOperationException) { hiddenMode = OperationIdMode.Optional; }
                if (hiddenMode != OperationIdMode.None)
                    errors.Add(
                        $"  {table.TableSchema}.{table.DbName} [{MetadataKeys.OperationId.Mode}]: a hidden table " +
                        "cannot record operation ids; no client write can reach it.");
            }
            foreach (var table in model.Tables)
            {
                OperationIdMode mode;
                try { mode = OperationIdConfig.ModeOf(table); }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"  {table.TableSchema}.{table.DbName} [{MetadataKeys.OperationId.Mode}]: {ex.Message}");
                    continue;
                }
                if (mode == OperationIdMode.None)
                    continue;
                optedIn.Add(table);

                bool requiresApproval;
                try { requiresApproval = ApprovalConfig.FromTable(table).RequiresApproval; }
                catch (InvalidOperationException) { continue; } // Reported by the approval validation.
                if (requiresApproval)
                    errors.Add(
                        $"  {table.TableSchema}.{table.DbName} [{MetadataKeys.OperationId.Mode}]: a table that " +
                        $"requires '{MetadataKeys.Approval.Marker}' cannot record operation ids.");

                if (mode == OperationIdMode.Required)
                    foreach (var key in EngineWriterKeys(table))
                        errors.Add(
                            $"  {table.TableSchema}.{table.DbName} [{MetadataKeys.OperationId.Mode}]: a " +
                            $"'{MetadataKeys.OperationId.Required}' table cannot set '{key}'; its engine writes " +
                            "carry no operation id.");
            }

            var operationsRecord = false;
            try { operationsRecord = OperationIdConfig.OperationModeOf(model) != OperationIdMode.None; }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  :root [{MetadataKeys.OperationId.Mode}]: {ex.Message}");
            }

            if (optedIn.Count == 0 && !operationsRecord)
                return; // Operation ids not in use: the store is optional.

            var storeName = model.GetMetadataValue(MetadataKeys.OperationId.Store);
            if (string.IsNullOrWhiteSpace(storeName))
            {
                errors.Add(optedIn.Count > 0
                    ? $"  :root [{MetadataKeys.OperationId.Store}]: {optedIn.Count} table(s) set " +
                      $"'{MetadataKeys.OperationId.Mode}' but no operation-id store is configured."
                    : $"  :root [{MetadataKeys.OperationId.Store}]: ':root' sets " +
                      $"'{MetadataKeys.OperationId.Mode}' for server operations but no operation-id store is configured.");
                return;
            }

            var store = OperationIdConfig.FindStore(model);
            if (store == null)
            {
                errors.Add(
                    $"  :root [{MetadataKeys.OperationId.Store}]: '{storeName}' does not name an existing table.");
                return;
            }
            if (!EngineTables.IsHiddenByRule(model, store))
                errors.Add(
                    $"  :root [{MetadataKeys.OperationId.Store}]: store table '{storeName}' must be " +
                    $"'{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Hidden}'; it holds every tenant's write results.");

            var missing = MetadataKeys.OperationId.Columns.Where(c => !DbColumnExists(store, c)).ToArray();
            if (missing.Length > 0)
                errors.Add(
                    $"  :root [{MetadataKeys.OperationId.Store}]: store table '{storeName}' is missing required " +
                    $"column(s): {string.Join(", ", missing)}. The store contract is: " +
                    $"{string.Join(", ", MetadataKeys.OperationId.Columns)}.");
            else if (!HasOwnerKey(store))
                errors.Add(
                    $"  :root [{MetadataKeys.OperationId.Store}]: store table '{storeName}' needs a primary key or " +
                    $"unique index over exactly ({string.Join(", ", OwnerKeyColumns)}); without it two concurrent " +
                    "writes under one id both commit.");
        }

        /// <summary>
        /// A store whose key columns ignore case or accents: a write whose key differs from a
        /// recorded one only so is refused as a reused id
        /// (<see cref="Modules.OperationId.OperationIdExecution.ReusedCode"/>). Only a collation whose
        /// name says so (<c>_CI</c> or <c>_AI</c>) is known here.
        /// </summary>
        internal static IReadOnlyList<string> OperationIdStoreAdvisories(IDbModel model)
        {
            if (OperationIdConfig.FindStore(model) is not { } store)
                return [];
            var loose = store.Columns
                .Where(c => OwnerKeyColumns.Contains(c.DbName, StringComparer.OrdinalIgnoreCase)
                    && c.Collation?.Split('_').Any(part =>
                        part.Equals("ci", StringComparison.OrdinalIgnoreCase) || part.Equals("ai", StringComparison.OrdinalIgnoreCase)) == true)
                .Select(c => $"{c.DbName} ({c.Collation})")
                .ToArray();
            return loose.Length == 0 ? [] :
            [
                $":root [{MetadataKeys.OperationId.Store}]: the key columns {string.Join(", ", loose)} of " +
                $"'{store.TableSchema}.{store.DbName}' ignore case or accents, so a write whose key differs from a " +
                "recorded one only so is refused as a reused operation id. Give the columns a binary collation.",
            ];
        }

        /// <summary>
        /// Fail-fast validation for uploads by token. Once a column's <c>file</c> value sets
        /// <c>upload</c>, the store naming <see cref="MetadataKeys.FileStorage.UploadStore"/>
        /// must exist, be hidden, carry every contract column and have the token hash as its whole
        /// primary key: the key is what makes one token one row, so a claim changes one row or none.
        /// A store named with no such column is checked too, so a typo is not found on the day the
        /// first column opts in.
        /// </summary>
        private static void ValidateFileUploadStore(IDbModel model, List<string> errors)
        {
            var byToken = 0;
            var storage = new FileStorageService();
            foreach (var (table, column) in model.Tables.SelectMany(t => t.Columns.Select(c => (t, c))))
            {
                try
                {
                    if (!Storage.Transfers.FileTransfers.TakesTokens(column))
                        continue;
                    byToken++;
                    if (Storage.Transfers.FileTransfers.ModeOf(column) == FileUploadMode.Presigned
                        && storage.GetBucketConfig(table, column, model) is { ProviderType: var provider }
                        && string.Equals(provider, "local", StringComparison.OrdinalIgnoreCase))
                        errors.Add(Problem(table, MetadataKeys.FileStorage.File,
                            $"{column.ColumnName}: {column.GetMetadataValue(MetadataKeys.FileStorage.File)}",
                            $"the local provider has no signed addresses; set 'upload:{MetadataKeys.FileStorage.UploadHosted}'"));
                }
                catch (InvalidOperationException) { } // Reported by the storage validation.
            }

            const string key = MetadataKeys.FileStorage.UploadStore;
            var storeName = model.GetMetadataValue(key);
            if (string.IsNullOrWhiteSpace(storeName))
            {
                if (byToken > 0)
                    errors.Add($"  :root [{key}]: {byToken} column(s) set 'upload' but no upload store is configured.");
                return;
            }

            var store = Storage.Transfers.UploadStoreConfig.FindStore(model);
            if (store is null)
            {
                errors.Add($"  :root [{key}]: '{storeName}' does not name an existing table.");
                return;
            }
            if (!EngineTables.IsHiddenByRule(model, store))
                errors.Add($"  :root [{key}]: store table '{storeName}' must be " +
                    $"'{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Hidden}'; it names every tenant's pending files.");
            var missing = MetadataKeys.FileStorage.UploadColumns.Where(c => !DbColumnExists(store, c)).ToArray();
            if (missing.Length > 0)
                errors.Add($"  :root [{key}]: store table '{storeName}' is missing required column(s): " +
                    $"{string.Join(", ", missing)}. The store contract is: {string.Join(", ", MetadataKeys.FileStorage.UploadColumns)}.");
            else if (store.KeyColumns.Select(c => c.DbName).ToArray() is not [var only]
                     || !string.Equals(only, MetadataKeys.FileStorage.UploadColumn.TokenHash, StringComparison.OrdinalIgnoreCase))
                errors.Add($"  :root [{key}]: store table '{storeName}' needs " +
                    $"'{MetadataKeys.FileStorage.UploadColumn.TokenHash}' as its primary key.");
        }

        private static readonly string[] OwnerKeyColumns =
        [
            MetadataKeys.OperationId.Column.Tenant,
            MetadataKeys.OperationId.Column.Caller,
            MetadataKeys.OperationId.Column.OperationId,
            MetadataKeys.OperationId.Column.Field,
        ];

        /// <summary>
        /// True when the store's primary key, or one of its unique indexes, covers exactly the owner
        /// key columns: the constraint the claim's insert relies on to make one id one record. A key
        /// over fewer columns would make two owners' ids collide; one over more would let one owner
        /// record an id twice.
        /// </summary>
        private static bool HasOwnerKey(IDbTable store)
        {
            static bool CoversExactly(IEnumerable<string> columns) =>
                columns.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(OwnerKeyColumns);

            var primaryKey = store.KeyColumns.Select(c => c.DbName).ToArray();
            return (primaryKey.Length > 0 && CoversExactly(primaryKey))
                || store.Indexes.Any(i => i.IsUnique && CoversExactly(i.ColumnNames));
        }

        /// <summary>
        /// Fail-fast validation for the transactional outbox contract. Once any table
        /// opts into <c>emit-events</c>, the model must name an <c>outbox-table</c>,
        /// that table must exist, and it must expose the full
        /// <see cref="MetadataKeys.Cdc.OutboxColumns"/> contract. A missing outbox or a
        /// column hole would surface only when the before-commit writer runs on the
        /// first mutation — aborting a real write in production — so catch it at model
        /// load instead.
        /// </summary>
        private static void ValidateCdcOutbox(IDbModel model, List<string> errors)
        {
            var emittingTables = model.Tables
                .Where(t =>
                {
                    try { return CdcEventConfig.FromTable(t).EmitsEvents; }
                    catch { return false; } // Token error already reported by ValidateCdcTokens.
                })
                .ToArray();

            if (emittingTables.Length == 0)
                return; // CDC not in use — outbox is optional.

            var outboxName = model.GetMetadataValue(MetadataKeys.Cdc.OutboxTable);
            if (string.IsNullOrWhiteSpace(outboxName))
            {
                errors.Add(
                    $"  :root [{MetadataKeys.Cdc.OutboxTable}]: {emittingTables.Length} table(s) set " +
                    $"'{MetadataKeys.Cdc.EmitEvents}' but no outbox table is configured; events have nowhere " +
                    "to be written. Set a model-level 'outbox-table' naming the transactional outbox.");
                return;
            }

            // Resolved through ModelTableReference — the same lookup the runtime outbox
            // writer uses — so a reference that validates here resolves to the same table
            // when the writer runs.
            var outboxTable = ModelTableReference.Find(model, outboxName);
            if (outboxTable == null)
            {
                errors.Add(
                    $"  :root [{MetadataKeys.Cdc.OutboxTable}]: '{outboxName}' does not name an existing table; " +
                    "the transactional outbox must exist in the database before events can be written.");
                return;
            }

            var missing = MetadataKeys.Cdc.OutboxColumns
                .Where(c => !DbColumnExists(outboxTable, c))
                .ToArray();

            if (missing.Length > 0)
            {
                errors.Add(
                    $"  :root [{MetadataKeys.Cdc.OutboxTable}]: outbox table '{outboxName}' is missing required " +
                    $"column(s): {string.Join(", ", missing)}. The outbox contract is: " +
                    $"{string.Join(", ", MetadataKeys.Cdc.OutboxColumns)}.");
            }

            // The claim columns are optional but go together: with one alone the dispatcher
            // could not claim rows, and would silently run as if it were the only host.
            if (Modules.Cdc.OutboxLeaseColumns.Partial(outboxTable))
            {
                errors.Add(
                    $"  :root [{MetadataKeys.Cdc.OutboxTable}]: outbox table '{outboxName}' has only one of the claim " +
                    $"columns {Modules.Cdc.OutboxLeaseColumns.ClaimedBy} and {Modules.Cdc.OutboxLeaseColumns.ClaimedUntil}; " +
                    "add both (several hosts draining the outbox) or neither (one host).");
            }

            // A table holding its events (hold-events) parks each one in the outbox with a
            // change-set id and a state, the same two columns OutboxMutationHook writes and
            // DeferredOutboxReleaseEngine releases by. Without them every held write fails.
            var holdingTables = emittingTables
                .Where(t =>
                {
                    try { return DeferredConfig.FromTable(t).HoldEvents; }
                    catch (InvalidOperationException) { return false; } // ValidateDeferred reports it.
                })
                .ToArray();
            if (holdingTables.Length == 0)
                return;

            var missingHold = new[] { Modules.Cdc.DeferredOutboxColumns.ChangeSetId, Modules.Cdc.DeferredOutboxColumns.State }
                .Where(c => !DbColumnExists(outboxTable, c))
                .ToArray();
            if (missingHold.Length > 0)
            {
                errors.Add(
                    $"  :root [{MetadataKeys.Cdc.OutboxTable}]: outbox table '{outboxName}' is missing column(s) " +
                    $"{string.Join(", ", missingHold)}, which '{MetadataKeys.Deferred.HoldEvents}' needs to park " +
                    $"held events (on {string.Join(", ", holdingTables.Select(t => $"{t.TableSchema}.{t.DbName}"))}).");
            }
        }

        /// <summary>
        /// Fail-fast validation for the model-level CDC subscription
        /// (<c>subscription-tables</c> / <c>subscription-tenant</c> /
        /// <c>subscription-redact</c>). The subscription routes fail-closed, so a malformed
        /// or dangling allow-list must be caught at model load rather than silently
        /// scoping delivery to nothing: a present-but-empty list value (<c>","</c>) and an
        /// allow-list entry that names no existing table are both rejected. Reuses
        /// <see cref="CdcSubscription.FromModel"/> for the present-but-empty guard so
        /// validation cannot drift from the runtime parse.
        /// </summary>
        private static void ValidateCdcSubscription(IDbModel model, List<string> errors)
        {
            try
            {
                CdcSubscription.FromModel(model);
            }
            catch (Exception ex)
            {
                // Present-but-empty list value; the message names the offending key.
                errors.Add($"  :root: {ex.Message}");
                return; // The table-existence loop below would re-throw the same parse error.
            }

            var tablesRaw = model.GetMetadataValue(MetadataKeys.Cdc.SubscriptionTables);
            if (string.IsNullOrWhiteSpace(tablesRaw))
                return; // No allow-list (subscription may be tenant/redact-only) — nothing to resolve.

            foreach (var entry in tablesRaw.Split(
                ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // Resolved through ModelTableReference — the same lookup the drain uses for
                // the outbox and aggregate tables — so an entry that validates here names
                // the same table the router gates on.
                if (ModelTableReference.Find(model, entry) is null)
                    errors.Add(
                        $"  :root [{MetadataKeys.Cdc.SubscriptionTables}]: '{entry}' does not name an existing " +
                        "table; a subscription allow-list entry must name a source table in the model.");
            }
        }

        /// <summary>
        /// Fail-fast validation for a table's temporal-history opt-in (<c>history</c> /
        /// <c>history-table</c> / <c>history-columns</c>). An unrecognized operation token
        /// leaves the table with no trail; a <c>history-columns</c> entry naming a missing
        /// column silently drops that column from the diff. Both holes are invisible until
        /// someone needs the history that was never written. Reuses
        /// <see cref="HistoryConfig.FromTable"/> so validation cannot drift from the
        /// runtime parse.
        /// </summary>
        private static void ValidateHistoryTokens(IDbTable table, List<string> errors)
        {
            HistoryConfig config;
            try
            {
                config = HistoryConfig.FromTable(table);
            }
            catch (Exception ex)
            {
                errors.Add(Problem(table, MetadataKeys.History.Enabled,
                    table.GetMetadataValue(MetadataKeys.History.Enabled), ex.Message));
                return;
            }

            if (!config.RecordsHistory)
            {
                // history-table / history-columns without 'history' record nothing: the
                // author believes the table is tracked and it is not.
                foreach (var key in new[] { MetadataKeys.History.Table, MetadataKeys.History.Columns, MetadataKeys.History.Writer })
                {
                    var value = table.GetMetadataValue(key);
                    if (!string.IsNullOrWhiteSpace(value))
                        errors.Add(Problem(table, key, value,
                            $"set without '{MetadataKeys.History.Enabled}'; the table records no history, " +
                            "so this key has no effect."));
                }
                return;
            }

            // The writer names every trail row by the table's full primary key and reads
            // rows back by it: with no key column every insert fails at read-back and
            // every update/delete is vetoed — the config can never record anything.
            if (!table.KeyColumns.Any())
                errors.Add(Problem(table, MetadataKeys.History.Enabled,
                    table.GetMetadataValue(MetadataKeys.History.Enabled),
                    "records history but the table has no primary-key column; a history row " +
                    "could not name the row it describes."));

            foreach (var column in config.TrackedColumns)
            {
                if (!DbColumnExists(table, column))
                    errors.Add(Problem(table, MetadataKeys.History.Columns, column,
                        "history-columns names a column that does not exist; its changes would never be recorded"));
            }
        }

        /// <summary>
        /// Fail-fast validation of the history-table contract. Every history-enabled table
        /// must resolve to a history table — its own <c>history-table</c> override, else the
        /// model-level default — that exists and carries the full
        /// <see cref="MetadataKeys.History.HistoryColumns"/> contract. Per-table and shared
        /// history tables share one shape, so one check covers both. Also rejects a table
        /// pointed at itself and a history table that itself records history: either would
        /// make the writer recurse into the trail it is writing.
        /// </summary>
        private static void ValidateHistoryTargets(IDbModel model, List<string> errors)
        {
            var configs = new List<(IDbTable Table, HistoryConfig Config)>();
            foreach (var table in model.Tables)
            {
                HistoryConfig config;
                try { config = HistoryConfig.FromTable(table); }
                catch { continue; } // Token error already reported by ValidateHistoryTokens.

                if (config.RecordsHistory)
                    configs.Add((table, config));
            }

            var requireScope = false;
            try
            {
                requireScope = RequiresHistoryScope(model);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  :root [{MetadataKeys.History.RequireScope}]: {ex.Message}");
            }

            if (configs.Count == 0)
                return; // History not in use — a model-level history-table is simply unused.

            foreach (var (table, config) in configs)
            {
                // A plugin history writer owns where the change goes: there is no history
                // table to check and no trail read field (HistorySurface returns none). A
                // history-table on such a table would never be written. The writer name
                // itself resolves against DI at write time, which fails closed.
                if (!HistoryConfig.UsesTableWriter(model, table))
                {
                    if (config.HistoryTableOverride is not null)
                        errors.Add(Problem(table, MetadataKeys.History.Table, config.HistoryTableOverride,
                            $"has no effect: '{MetadataKeys.History.Writer}: {HistoryConfig.ResolveWriterName(model, table)}' " +
                            $"stores this table's changes. Remove '{MetadataKeys.History.Table}', or use " +
                            $"'{MetadataKeys.History.Writer}: {MetadataKeys.History.DefaultWriter}'."));
                    continue;
                }

                // A trail read field that collides with another table's generated name is
                // reported by ValidateGeneratedNames, with every other generated name.
                var readField = Schema.HistorySurface.HistoryFieldName(table);

                // A policy row scope is an arbitrary expression evaluated against the
                // TRACKED table's rows; the history table has no materialized column
                // to re-apply it to, so the generated trail read field cannot enforce
                // it — trail rows of rows the caller is scoped OUT of would be
                // readable. There is no per-table grant to opt the trail out of the
                // row scope, so the combination is rejected outright rather than
                // silently exposing scoped-out history.
                if (TryReadPolicy(table) is { RowScopeExpression: not null })
                {
                    errors.Add(Problem(table, MetadataKeys.Policy.RowScope,
                        table.GetMetadataValue(MetadataKeys.Policy.RowScope),
                        $"cannot be combined with '{MetadataKeys.History.Enabled}': the policy row scope is an " +
                        "arbitrary expression with no materialized column on the history table, so the generated " +
                        $"'{readField}' trail read field cannot enforce it and would expose trail rows the caller's " +
                        "row scope hides. Remove the row scope, or disable history on this table."));
                }

                var targetName = config.ResolveTargetName(model);
                if (targetName is null)
                {
                    errors.Add(Problem(table, MetadataKeys.History.Enabled,
                        table.GetMetadataValue(MetadataKeys.History.Enabled),
                        $"records history but no '{MetadataKeys.History.Table}' is configured on the table " +
                        "or on the model; history rows have nowhere to be written."));
                    continue;
                }

                // Resolved through ModelTableReference — the same lookup the change-history
                // writer uses — so a reference that validates here resolves to the same
                // table when the writer runs.
                var target = ModelTableReference.Find(model, targetName);
                if (target == null)
                {
                    errors.Add(Problem(table, MetadataKeys.History.Table, targetName,
                        "does not name an existing table; the history table must exist in the database " +
                        "before changes can be recorded."));
                    continue;
                }

                if (ReferenceEquals(target, table))
                {
                    errors.Add(Problem(table, MetadataKeys.History.Table, targetName,
                        "names the tracked table itself; each recorded change would write a row into the " +
                        "table being tracked."));
                    continue;
                }

                if (HistoryRecords(target))
                {
                    errors.Add(Problem(table, MetadataKeys.History.Table, targetName,
                        $"names a table that itself sets '{MetadataKeys.History.Enabled}'; a history table " +
                        "cannot be tracked, or writing a history row would record a change of its own."));
                    continue;
                }

                var missing = MetadataKeys.History.HistoryColumns
                    .Where(c => !DbColumnExists(target, c))
                    .ToArray();

                if (missing.Length > 0)
                {
                    errors.Add(Problem(table, MetadataKeys.History.Table, targetName,
                        $"history table is missing required column(s): {string.Join(", ", missing)}. " +
                        $"The history contract is: {string.Join(", ", MetadataKeys.History.HistoryColumns)}."));
                }

                // A tenant-filtered tracked table materializes its tenant scope value into
                // every trail row (history reads are authorized by plain column predicates),
                // so the target must physically carry a column of the tenant column's name.
                // A shared target serving tables with DIFFERENT tenant column names must
                // carry every one of them — each table checks its own name here — or split
                // via per-table overrides.
                var scopeColumn = HistoryConfig.ResolveTenantScopeColumn(table);

                // A tenant column that shares a name with a fixed contract column would
                // pass the existence check below trivially — every target has 'op', 'id',
                // ... — and the writer's scope copy would then silently overwrite the
                // contract value in every trail row (or break on the identity column).
                // The contract names are the same on every target, so no history-table
                // override can resolve this; only renaming the column or opting the
                // table out of history can.
                if (scopeColumn is not null
                    && MetadataKeys.History.HistoryColumns.Contains(scopeColumn, StringComparer.OrdinalIgnoreCase))
                {
                    errors.Add(Problem(table, MetadataKeys.Security.TenantFilter, scopeColumn,
                        $"the tenant column's name collides with the history column contract " +
                        $"({string.Join(", ", MetadataKeys.History.HistoryColumns)}); materializing the tenant " +
                        $"scope would overwrite the trail's own '{scopeColumn}' value in every history row. " +
                        "Rename the tenant column or disable history on this table — the contract names are " +
                        $"fixed, so a '{MetadataKeys.History.Table}' override cannot avoid the collision."));
                    continue;
                }

                if (scopeColumn is not null && !DbColumnExists(target, scopeColumn))
                {
                    errors.Add(Problem(table, MetadataKeys.Security.TenantFilter, scopeColumn,
                        $"tracked table is tenant-filtered, but its history table '{targetName}' has no " +
                        $"'{scopeColumn}' column. Every trail row materializes the tracked row's tenant scope " +
                        "so history reads can be authorized by plain column predicates; add a nullable " +
                        $"'{scopeColumn}' column to '{targetName}', or point this table at its own " +
                        $"'{MetadataKeys.History.Table}' override."));
                }

                if (requireScope && UnscopedTrail(model, table) is { } unscoped)
                    errors.Add(Problem(table, MetadataKeys.Security.AutoFilter,
                        table.GetMetadataValue(MetadataKeys.Security.AutoFilter), unscoped));
            }
        }

        /// <summary>
        /// Why <paramref name="table"/>'s <c>auto-filter</c> does not scope its trail, or null when
        /// it does, the history table declares its own row filter, or there is nothing to scope.
        /// </summary>
        private static string? UnscopedTrail(IDbModel model, IDbTable table)
        {
            IReadOnlyList<string> missing;
            try { missing = HistoryAutoFilterScope.For(model, table).MissingColumns; }
            catch (BifrostExecutionError) { return null; } // ValidateAutoFilter reports a value that does not parse.
            if (missing.Count == 0)
                return null;

            var historyTable = HistoryConfig.FromTable(table).ResolveTargetName(model);
            return $"does not scope '{Schema.HistorySurface.HistoryFieldName(table)}': the history table '{historyTable}' " +
                   $"carries no scope column for {string.Join(", ", missing.Select(c => $"'{c}'"))}. Give it a nullable column of " +
                   "the same name, type and size for each, and every entry records the row's value there. A name the history contract uses " +
                   $"({string.Join(", ", MetadataKeys.History.HistoryColumns)}) cannot be one: rename the column, or set " +
                   $"'{MetadataKeys.Security.AutoFilter}' or '{MetadataKeys.Policy.RowScope}' on the history table itself.";
        }

        /// <summary>
        /// The tracked tables whose <c>auto-filter</c> does not scope their trail, for a model
        /// without <c>history-require-scope</c>, which refuses them instead. Logged at Warning by
        /// <c>DbModelLoader.BuildModel</c>.
        /// </summary>
        internal static IReadOnlyList<string> HistoryScopeAdvisories(IDbModel model)
            => model.Tables
                .Select(table => (Table: table, Reason: UnscopedTrail(model, table)))
                .Where(entry => entry.Reason is not null)
                .Select(entry => $"{entry.Table.TableSchema}.{entry.Table.DbName} [{MetadataKeys.Security.AutoFilter}] {entry.Reason} " +
                                 $"':root {{ {MetadataKeys.History.RequireScope}: enabled }}' makes this a load error.")
                .ToList();

        /// <summary>
        /// The tracked tables that a host's own <see cref="IFilterTransformer"/> applies to while it
        /// does not apply to the history table: its predicate is code over the tracked table's rows, so
        /// the trail cannot repeat it. Keyed by the qualified table name.
        /// <para>Asked without a caller, as there is none at model load: a transformer that throws
        /// counts as applying to the tracked table and as not applying to the history table.</para>
        /// </summary>
        internal static IReadOnlyDictionary<string, string> HistoryRowFilterAdvisories(
            IDbModel model, IReadOnlyCollection<IFilterTransformer> transformers)
        {
            var hostOwned = transformers.Where(IsHostOwned).ToList();
            var advisories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (hostOwned.Count == 0)
                return advisories;

            foreach (var table in model.Tables)
            {
                if (Schema.HistorySurface.ResolveReadTarget(model, table) is not { } historyTable)
                    continue;
                var unscoped = hostOwned
                    .Where(t => Applies(t, table, whenItThrows: true) && !Applies(t, historyTable, whenItThrows: false))
                    .Select(t => $"'{t.GetType().Name}'")
                    .Distinct()
                    .ToList();
                if (unscoped.Count == 0)
                    continue;
                advisories[$"{table.TableSchema}.{table.DbName}"] =
                    $"{table.TableSchema}.{table.DbName} [{MetadataKeys.History.Enabled}] the filter transformer(s) " +
                    $"{string.Join(", ", unscoped)} apply to this table and not to its history table " +
                    $"'{historyTable.TableSchema}.{historyTable.DbName}', so they do not scope " +
                    $"'{Schema.HistorySurface.HistoryFieldName(table)}'. Make each one apply to the history table too, " +
                    $"turn '{MetadataKeys.History.Enabled}' off on this table, or store its changes with a " +
                    $"'{MetadataKeys.History.Writer}' plugin.";
            }
            return advisories;

            bool Applies(IFilterTransformer transformer, IDbTable table, bool whenItThrows)
            {
                try
                {
                    return transformer.AppliesTo(table, new QueryTransformContext
                    {
                        Model = model,
                        UserContext = new Dictionary<string, object?>(),
                        QueryType = QueryModel.QueryType.Standard,
                        Path = table.GraphQlName,
                        IsNestedQuery = false,
                    });
                }
                catch (Exception)
                {
                    return whenItThrows;
                }
            }
        }

        /// <summary>Whether <paramref name="transformer"/> is the host's own code, not one this library ships.</summary>
        internal static bool IsHostOwned(IFilterTransformer transformer)
            => transformer.GetType().Assembly != typeof(IFilterTransformer).Assembly;

        /// <summary>Whether <c>history-require-scope</c> is on. <see cref="Validate"/> reports a value that is not a switch.</summary>
        internal static bool RequiresHistoryScope(IDbModel model)
            => MetadataSwitch.ParseStrict(
                model.GetMetadataValue(MetadataKeys.History.RequireScope), defaultValue: false, MetadataKeys.History.RequireScope);

        private static bool HistoryRecords(IDbTable table)
        {
            try { return HistoryConfig.FromTable(table).RecordsHistory; }
            catch { return false; } // Token error already reported by ValidateHistoryTokens.
        }

        /// <summary>
        /// Fail-fast validation for the chat metadata contract (<c>chat-*</c>). The chat
        /// tables are user-supplied, so every structural assumption the chat surface will
        /// make must hold at model load: exactly one conversations/messages pair, mapped
        /// columns that exist with the right types, a message FK that actually reaches
        /// the conversations table's single-column PK, published tables, and no overlap
        /// with history TARGETS (chat tables MAY be history-ENABLED — that composes).
        /// Reuses <see cref="ChatConfig.FromTable"/> / <see cref="ChatConfig.FromModel"/>
        /// so validation cannot drift from the runtime parse.
        /// </summary>
        private static void ValidateChat(IDbModel model, List<string> errors)
        {
            // Per-table parse errors first (unknown tokens, present-but-empty values,
            // mapping keys on the wrong table, incomplete messages mapping), attributed
            // to the offending table + key.
            var parseFailed = false;
            foreach (var table in model.Tables)
            {
                try
                {
                    ChatConfig.FromTable(table);
                }
                catch (Exception ex)
                {
                    var key = FirstPresentChatKey(table);
                    errors.Add(Problem(table, key, table.GetMetadataValue(key), ex.Message));
                    parseFailed = true;
                }
            }

            if (parseFailed)
                return; // Pair resolution would re-throw the same parse errors.

            ChatModelConfig? chat;
            try
            {
                chat = ChatConfig.FromModel(model);
            }
            catch (Exception ex)
            {
                // Pair-level problem (multiples, half a pair); the message names the
                // offending tables and keys.
                errors.Add($"  {ex.Message}");
                return;
            }

            if (chat == null)
                return; // Chat not in use.

            ValidateChatTablePublication(model, chat.ConversationsTable, MetadataKeys.Chat.Conversations, errors);
            ValidateChatTablePublication(model, chat.MessagesTable, MetadataKeys.Chat.Messages, errors);
            ValidateChatConversations(chat, errors);
            ValidateChatMessages(chat, errors);
        }

        // Both chat tables must be ordinary published tables: the chat surface is built
        // on the generated schema, and history targets are system tables whose reads the
        // intent executors reject outright.
        private static void ValidateChatTablePublication(
            IDbModel model, IDbTable table, string optInKey, List<string> errors)
        {
            if (table.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                errors.Add(Problem(table, optInKey, table.GetMetadataValue(optInKey),
                    $"a chat table must be published; '{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Hidden}' " +
                    "removes it from the schema the chat surface is built on. Unhide the table or remove the chat opt-in."));

            if (Schema.HistorySurface.IsHistoryTarget(model, table))
                errors.Add(Problem(table, optInKey, table.GetMetadataValue(optInKey),
                    $"a chat table cannot be a history target (a table named by some '{MetadataKeys.History.Table}'): " +
                    "history targets are unpublished system tables whose reads are rejected. Point that " +
                    $"'{MetadataKeys.History.Table}' elsewhere. A chat table MAY itself set " +
                    $"'{MetadataKeys.History.Enabled}' — recording chat history composes."));
        }

        private static void ValidateChatConversations(ChatModelConfig chat, List<string> errors)
        {
            var table = chat.ConversationsTable;
            var pks = table.KeyColumns.ToArray();

            // The conversation FK is a single column, so the conversations PK must be a
            // single column too — a composite PK cannot be referenced by it.
            if (pks.Length == 0)
                errors.Add(Problem(table, MetadataKeys.Chat.Conversations,
                    table.GetMetadataValue(MetadataKeys.Chat.Conversations),
                    "the conversations table has no primary-key column; messages reference conversations by primary key."));
            else if (pks.Length > 1)
                errors.Add(Problem(table, MetadataKeys.Chat.Conversations,
                    table.GetMetadataValue(MetadataKeys.Chat.Conversations),
                    $"the conversations table has a composite primary key ({string.Join(", ", pks.Select(c => c.ColumnName))}); " +
                    $"'{MetadataKeys.Chat.ConversationFk}' is a single column, so a single-column primary key is required."));
            else
                ValidateChatOrderingKey(table, MetadataKeys.Chat.Conversations, pks[0],
                    "the chat surface lists conversations newest first by ordering on this key descending", errors);

            var title = chat.ConversationsConfig.TitleColumn;
            if (title != null && !DbColumnExists(table, title))
                errors.Add(Problem(table, MetadataKeys.Chat.Title, title,
                    "column does not exist on the conversations table"));
        }

        private static void ValidateChatMessages(ChatModelConfig chat, List<string> errors)
        {
            var table = chat.MessagesTable;
            var config = chat.MessagesConfig;

            var pks = table.KeyColumns.ToArray();
            if (pks.Length == 0)
                errors.Add(Problem(table, MetadataKeys.Chat.Messages,
                    table.GetMetadataValue(MetadataKeys.Chat.Messages),
                    "the messages table has no primary-key column."));
            else if (pks.Length > 1)
                errors.Add(Problem(table, MetadataKeys.Chat.Messages,
                    table.GetMetadataValue(MetadataKeys.Chat.Messages),
                    $"the messages table has a composite primary key ({string.Join(", ", pks.Select(c => c.ColumnName))}); " +
                    "message paging breaks created-at ties by ordering on a single key column, so a single-column " +
                    "primary key is required."));
            else
                ValidateChatOrderingKey(table, MetadataKeys.Chat.Messages, pks[0],
                    "message paging breaks created-at ties by ordering on this key ascending", errors);

            ValidateChatColumn(table, MetadataKeys.Chat.Role, config.RoleColumn!,
                ChatConfig.StringColumnTypes, "string-typed", errors);
            ValidateChatColumn(table, MetadataKeys.Chat.Content, config.ContentColumn!,
                ChatConfig.StringColumnTypes, "string-typed", errors);
            ValidateChatColumn(table, MetadataKeys.Chat.CreatedAt, config.CreatedAtColumn!,
                ChatConfig.DateTimeColumnTypes, "date/time-typed", errors);
            ValidateChatConversationFk(chat, errors);
        }

        // The chat surface's ordering contract — conversations newest first (key desc),
        // message paging tiebreak (key asc) — is only true for a monotonic integer key;
        // a GUID (or other non-integer) key orders randomly and would break it silently,
        // so the contract is made impossible to misconfigure at model load.
        private static void ValidateChatOrderingKey(
            IDbTable table, string optInKey, ColumnDto keyColumn, string orderingContract, List<string> errors)
        {
            if (!ChatConfig.IntegerKeyColumnTypes.Contains(Utils.StringNormalizer.NormalizeType(keyColumn.DataType)))
                errors.Add(Problem(table, optInKey, table.GetMetadataValue(optInKey),
                    $"primary-key column '{keyColumn.ColumnName}' has type '{keyColumn.DataType}', but {orderingContract}; " +
                    "that ordering is only creation order for a monotonic integer-typed key " +
                    $"({string.Join("/", ChatConfig.IntegerKeyColumnTypes.OrderBy(t => t, StringComparer.Ordinal))}). " +
                    "Use an integer identity key for this chat table."));
        }

        private static void ValidateChatColumn(
            IDbTable table, string key, string columnName,
            IReadOnlySet<string> allowedTypes, string typeRequirement, List<string> errors)
        {
            if (!table.ColumnLookup.TryGetValue(columnName, out var column))
            {
                errors.Add(Problem(table, key, columnName, "column does not exist on the messages table"));
                return;
            }

            // The string family goes through the shared helper, so declared lengths
            // (SQLite "VARCHAR(100)") and every engine's spelling match.
            var allowed = ReferenceEquals(allowedTypes, DeclaredTypeFacts.CharacterTypeNames)
                ? DeclaredTypeFacts.IsCharacterType(column.DataType)
                : allowedTypes.Contains(Utils.StringNormalizer.NormalizeType(column.DataType));
            if (!allowed)
                errors.Add(Problem(table, key, columnName,
                    $"column '{column.ColumnName}' has type '{column.DataType}'; the {key} column must be {typeRequirement}."));
        }

        // The chat surface joins messages to conversations through this column, so the
        // reference must be a real relationship — a declared FK or a name-matched link —
        // that reaches the conversations table's PK, not merely a
        // column that happens to hold ids.
        private static void ValidateChatConversationFk(ChatModelConfig chat, List<string> errors)
        {
            var messages = chat.MessagesTable;
            var conversations = chat.ConversationsTable;
            var fk = chat.MessagesConfig.ConversationFkColumn!;

            if (!DbColumnExists(messages, fk))
            {
                errors.Add(Problem(messages, MetadataKeys.Chat.ConversationFk, fk,
                    "column does not exist on the messages table"));
                return;
            }

            var pks = conversations.KeyColumns.ToArray();
            if (pks.Length != 1)
                return; // Missing/composite PK already reported by ValidateChatConversations.

            var linksToConversations = messages.SingleLinks.Values
                .Where(link =>
                    string.Equals(link.ParentTable.TableSchema, conversations.TableSchema, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(link.ParentTable.DbName, conversations.DbName, StringComparison.OrdinalIgnoreCase)
                    && link.ChildIds.Any(c => string.Equals(c.ColumnName, fk, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

            var referencesPk = linksToConversations.Any(link =>
                !link.IsComposite
                && string.Equals(link.ChildId.ColumnName, fk, StringComparison.OrdinalIgnoreCase)
                && string.Equals(link.ParentId.ColumnName, pks[0].ColumnName, StringComparison.OrdinalIgnoreCase));
            if (referencesPk)
                return;

            // A composite FK exposes the chat column only as one component of a
            // multi-column key. The chat surface joins messages to conversations on the
            // single chat-conversation-fk column; joining on part of a composite key
            // would silently mix conversations across the remaining key columns'
            // values — reject it by name rather than fall through to the generic error.
            var composite = linksToConversations.FirstOrDefault(link => link.IsComposite);
            if (composite != null)
            {
                errors.Add(Problem(messages, MetadataKeys.Chat.ConversationFk, fk,
                    $"column '{fk}' reaches the conversations table '{conversations.TableSchema}.{conversations.DbName}' " +
                    $"only through the composite foreign key '{composite.Name}' " +
                    $"({string.Join(", ", composite.ChildIds.Select(c => c.ColumnName))}). The chat surface joins on this " +
                    "single column, and joining on part of a composite key would mix conversations across the remaining " +
                    $"key columns; '{MetadataKeys.Chat.ConversationFk}' requires a single-column foreign key to the " +
                    "conversations table's primary key."));
                return;
            }

            errors.Add(Problem(messages, MetadataKeys.Chat.ConversationFk, fk,
                $"column '{fk}' does not reference the conversations table " +
                $"'{conversations.TableSchema}.{conversations.DbName}' primary key '{pks[0].ColumnName}'. " +
                "Declare a foreign key from the messages table " +
                "to the conversations table's primary key."));
        }

        // Picks the chat metadata key actually present on the table so a parse failure
        // is attributed to the real source rather than always to chat-conversations.
        private static string FirstPresentChatKey(IDbTable table)
        {
            var keys = new[]
            {
                MetadataKeys.Chat.Conversations,
                MetadataKeys.Chat.Messages,
                MetadataKeys.Chat.Title,
                MetadataKeys.Chat.Role,
                MetadataKeys.Chat.Content,
                MetadataKeys.Chat.ConversationFk,
                MetadataKeys.Chat.CreatedAt,
            };
            return keys.FirstOrDefault(table.Metadata.ContainsKey) ?? MetadataKeys.Chat.Conversations;
        }

        /// <summary>
        /// Fail-fast validation for the chat-connector metadata contract
        /// (<c>chat-connector</c> + media/plan/tool-description keys). A connector
        /// exposes its table to the chat LLM as a Claude tool, so every structural
        /// assumption the tool generator will make must hold at model load: a published,
        /// non-system table; a media column that exists and is binary- or string-typed
        /// (the serving mode is derived from that type); a string-typed caption column;
        /// and a primary key behind gated plan writes. Reuses
        /// <see cref="ChatConnectorConfig.FromTable"/> so validation cannot drift from
        /// the runtime parse.
        /// </summary>
        private static void ValidateChatConnectors(IDbModel model, List<string> errors)
        {
            foreach (var table in model.Tables)
            {
                ChatConnectorConfig config;
                try
                {
                    config = ChatConnectorConfig.FromTable(table);
                }
                catch (Exception ex)
                {
                    // Parse errors (unknown type/operation tokens, empty values, mapping
                    // keys without their type token), attributed to the offending key.
                    var key = OffendingChatConnectorKey(table, ex.Message);
                    errors.Add(Problem(table, key, table.GetMetadataValue(key), ex.Message));
                    continue;
                }

                if (!config.IsConnector)
                    continue;

                // The chat pair tables (chat-conversations / chat-messages) MAY also be
                // connectors — deliberately. "Explore my own conversation history" is a
                // legitimate tool, the pair tables are ordinary published tables, and the
                // row-scope transformers guard connector reads exactly as they guard the
                // chat store's. Rejecting the combination here would be an arbitrary
                // restriction; pinned by test.

                // A connector tool is built on the generated schema, so its table must
                // be published; history targets are unpublished system tables whose
                // reads the intent executors reject outright.
                if (table.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                    errors.Add(Problem(table, MetadataKeys.ChatConnector.Marker,
                        table.GetMetadataValue(MetadataKeys.ChatConnector.Marker),
                        $"a chat-connector table must be published; '{MetadataKeys.Ui.Visibility}: " +
                        $"{MetadataKeys.Ui.Hidden}' removes it from the schema the connector tools are built on. " +
                        "Unhide the table or remove the connector opt-in."));

                if (Schema.HistorySurface.IsHistoryTarget(model, table))
                    errors.Add(Problem(table, MetadataKeys.ChatConnector.Marker,
                        table.GetMetadataValue(MetadataKeys.ChatConnector.Marker),
                        $"a chat-connector table cannot be a history target (a table named by some " +
                        $"'{MetadataKeys.History.Table}'): history targets are unpublished system tables whose " +
                        $"reads are rejected. Point that '{MetadataKeys.History.Table}' elsewhere. A connector " +
                        $"table MAY itself set '{MetadataKeys.History.Enabled}' — recording its changes composes."));

                if (config.Media)
                    ValidateChatConnectorMedia(table, config, errors);

                // Plan writes target rows by primary key; a keyless table cannot name
                // the row a plan step would update or delete. Explore needs no extra
                // structure — any published table qualifies.
                if (config.Plan && !table.KeyColumns.Any())
                    errors.Add(Problem(table, MetadataKeys.ChatConnector.Marker,
                        table.GetMetadataValue(MetadataKeys.ChatConnector.Marker),
                        $"a '{MetadataKeys.ChatConnector.TypePlan}' connector requires a primary-key column; " +
                        "gated writes could not name the row they target."));

                // Plan tools name the row by its key columns, so a hidden key column leaves the
                // tool unable to address rows; the connector refuses it on every chat request.
                if (config.Plan && table.KeyColumns.Any(c => c.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden)))
                    errors.Add(Problem(table, MetadataKeys.ChatConnector.Marker,
                        table.GetMetadataValue(MetadataKeys.ChatConnector.Marker),
                        $"a '{MetadataKeys.ChatConnector.TypePlan}' connector cannot hide a primary-key column " +
                        $"('{MetadataKeys.Ui.Visibility}: {MetadataKeys.Ui.Hidden}'); plan tools address rows by " +
                        "naming the key. Unhide the key column or remove the plan opt-in."));
            }
        }

        private static void ValidateChatConnectorMedia(
            IDbTable table, ChatConnectorConfig config, List<string> errors)
        {
            // Media references address rows by a SINGLE id — the binary fetch route
            // (bifrost-media://<table>/<id>) and the vision view_image_id input both
            // carry one key value. Keyless and composite-key tables alike have no
            // such id, so the tool the connector would generate could never work;
            // fail at model load, not on the first chat request's tool-set build.
            if (table.KeyColumns.Count() != 1)
                errors.Add(Problem(table, MetadataKeys.ChatConnector.Marker,
                    table.GetMetadataValue(MetadataKeys.ChatConnector.Marker),
                    $"a '{MetadataKeys.ChatConnector.TypeMedia}' connector requires exactly one primary-key " +
                    "column; media references address rows by a single id."));

            var mediaColumn = config.MediaColumn!;

            // The media pipeline serves the RAW column value: the fetch endpoint and
            // vision loads stream the bytes straight off the row, and URL mode hands
            // the string out verbatim — none of them decrypt, so an encrypted media
            // column would serve ciphertext (and break every vision call at runtime).
            if (table.ColumnLookup.TryGetValue(mediaColumn, out var resolvedMediaColumn)
                && !string.IsNullOrWhiteSpace(resolvedMediaColumn.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
                errors.Add(Problem(table, MetadataKeys.ChatConnector.MediaColumn, mediaColumn,
                    $"column '{resolvedMediaColumn.ColumnName}' is encrypted ('{MetadataKeys.Crypto.Encrypt}'); " +
                    "media serving streams the raw column value and cannot decrypt it. Use an unencrypted column."));

            if (!table.ColumnLookup.ContainsKey(mediaColumn))
            {
                errors.Add(Problem(table, MetadataKeys.ChatConnector.MediaColumn, mediaColumn,
                    "column does not exist on the connector table"));
            }
            else if (config.MediaMode is null)
            {
                // The column resolved but has neither servable type, so no mode can be
                // derived: it can hold neither bytes (binary mode) nor a URL (URL mode).
                var column = table.ColumnLookup[mediaColumn];
                errors.Add(Problem(table, MetadataKeys.ChatConnector.MediaColumn, mediaColumn,
                    $"column '{column.ColumnName}' has type '{column.DataType}'; the media column must be " +
                    $"binary-typed (served as bytes: {TypeList(ChatConnectorConfig.BinaryColumnTypes)}) or " +
                    $"string-typed (served as a URL: {TypeList(ChatConfig.StringColumnTypes)})."));
            }
            else if (config.VisionEnabled && config.MediaMode == ChatMediaMode.Url)
            {
                // Vision input sends server-held bytes to the model; a URL-mode media
                // column holds no bytes, so the flag would either be silently dead or
                // require the server to fetch arbitrary URLs — both rejected.
                errors.Add(Problem(table, MetadataKeys.ChatConnector.MediaVision,
                    table.GetMetadataValue(MetadataKeys.ChatConnector.MediaVision),
                    $"'{MetadataKeys.ChatConnector.MediaVision}' requires a binary-typed media column: vision " +
                    $"input attaches server-held bytes, and string-typed column '{mediaColumn}' serves URLs. " +
                    "Remove the key or store the media bytes in a binary column."));
            }

            var caption = config.MediaCaptionColumn;
            if (caption == null)
                return;

            if (!table.ColumnLookup.TryGetValue(caption, out var captionColumn))
                errors.Add(Problem(table, MetadataKeys.ChatConnector.MediaCaption, caption,
                    "column does not exist on the connector table"));
            else if (!DeclaredTypeFacts.IsCharacterType(captionColumn.DataType))
                errors.Add(Problem(table, MetadataKeys.ChatConnector.MediaCaption, caption,
                    $"column '{captionColumn.ColumnName}' has type '{captionColumn.DataType}'; the " +
                    $"{MetadataKeys.ChatConnector.MediaCaption} column must be string-typed."));
        }

        private static string TypeList(IReadOnlySet<string> types) =>
            string.Join("/", types.OrderBy(t => t, StringComparer.Ordinal));

        // Attributes a chat-connector parse failure to the actual offending key: the
        // parse errors always name their key, so prefer the present key the message
        // names (specific mapping keys before the marker, which the stray-key messages
        // also mention), falling back to the first key present on the table.
        private static string OffendingChatConnectorKey(IDbTable table, string errorMessage)
        {
            var keys = new[]
            {
                MetadataKeys.ChatConnector.MediaColumn,
                MetadataKeys.ChatConnector.MediaVision,
                MetadataKeys.ChatConnector.MediaCaption,
                MetadataKeys.ChatConnector.PlanOperations,
                MetadataKeys.ChatConnector.ToolDescription,
                MetadataKeys.ChatConnector.Marker,
            };
            return keys.FirstOrDefault(k => table.Metadata.ContainsKey(k) && errorMessage.Contains($"'{k}'"))
                ?? keys.FirstOrDefault(table.Metadata.ContainsKey)
                ?? MetadataKeys.ChatConnector.Marker;
        }

        /// <summary>
        /// Fail-fast validation for field-level encryption (<c>encrypt</c> / <c>key-ref</c>
        /// / <c>mask</c> / <c>unmask-role</c> / <c>blind-index</c>). These are security
        /// keys: a typo'd algorithm, an unparseable key-ref, or a blind-index naming a
        /// missing column would either fail to encrypt (leaking plaintext at rest) or
        /// throw deep in the mutation pipeline on the first write. Reject at model load.
        /// </summary>
        private static void ValidateFeed(IDbTable table, List<string> errors)
        {
            var config = FeedConfig.FromTable(table);
            var feedKeys = new[]
            {
                MetadataKeys.Feed.Timestamp,
                MetadataKeys.Feed.Title,
                MetadataKeys.Feed.Body,
                MetadataKeys.Feed.Link,
            };
            var configuredKeys = feedKeys.Where(key => table.Metadata.ContainsKey(key)).ToArray();

            if (configuredKeys.Length == 0)
                return;

            if (!config.IsEnabled)
            {
                errors.Add(Problem(table, MetadataKeys.Feed.Timestamp,
                    table.GetMetadataValue(MetadataKeys.Feed.Timestamp),
                    "feed-* metadata requires a non-empty feed-timestamp column to opt the table into publication"));
                return;
            }

            if (!table.ColumnLookup.TryGetValue(config.TimestampColumn!, out var timestampColumn))
            {
                errors.Add(Problem(table, MetadataKeys.Feed.Timestamp, config.TimestampColumn,
                    "column does not exist"));
            }
            else if (!TemporalColumnTypes.IsTimestamp(timestampColumn.EffectiveDataType))
            {
                errors.Add(Problem(table, MetadataKeys.Feed.Timestamp, config.TimestampColumn,
                    $"column '{timestampColumn.ColumnName}' has type '{timestampColumn.EffectiveDataType}'; feed timestamps must be date/time-typed"));
            }

            if (string.IsNullOrWhiteSpace(config.TitleTemplate))
            {
                errors.Add(Problem(table, MetadataKeys.Feed.Title, config.TitleTemplate,
                    "a feed requires a non-empty title column or {column} template"));
            }
            else
            {
                ValidateFeedTemplate(table, MetadataKeys.Feed.Title, config.TitleTemplate, true, errors);
            }

            if (string.IsNullOrWhiteSpace(config.BodyColumn))
            {
                errors.Add(Problem(table, MetadataKeys.Feed.Body, config.BodyColumn,
                    "a feed requires a non-empty body column"));
            }
            else
            {
                ValidateUnencryptedFeedColumn(table, MetadataKeys.Feed.Body, config.BodyColumn, errors);
            }

            if (!string.IsNullOrWhiteSpace(config.LinkTemplate))
                ValidateFeedTemplate(table, MetadataKeys.Feed.Link, config.LinkTemplate, false, errors);

            var primaryKeys = table.KeyColumns.ToArray();
            if (primaryKeys.Length == 0)
            {
                errors.Add(Problem(table, MetadataKeys.Feed.Timestamp, config.TimestampColumn,
                    "a feed table requires at least one primary-key column so item GUIDs and stable ordering can identify rows"));
            }
        }

        private static void ValidateFeedTemplate(
            IDbTable table, string metadataKey, string template, bool titleTemplate, List<string> errors)
        {
            if (FeedConfig.HasMalformedPlaceholders(template))
            {
                errors.Add(Problem(table, metadataKey, template,
                    "template contains malformed placeholders; only schema-derived {column} placeholders are allowed"));
                return;
            }

            var placeholders = FeedConfig.GetPlaceholders(template);
            if (placeholders.Count == 0 && titleTemplate)
            {
                // A bare title value is a column shorthand. Other literal text remains a
                // valid template, but a title must still come from a row.
                ValidateUnencryptedFeedColumn(table, metadataKey, template, errors);
                return;
            }

            foreach (var placeholder in placeholders)
            {
                if (!TryGetSchemaColumn(table, placeholder, out var column))
                {
                    errors.Add(Problem(table, metadataKey, placeholder,
                        "template placeholder does not name a schema column"));
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
                {
                    errors.Add(Problem(table, metadataKey, placeholder,
                        $"column '{column.ColumnName}' is field-encrypted ('{MetadataKeys.Crypto.Encrypt}'); feed templates must use unencrypted columns"));
                }
            }
        }

        private static void ValidateUnencryptedFeedColumn(IDbTable table, string metadataKey, string columnName, List<string> errors)
        {
            if (!table.ColumnLookup.TryGetValue(columnName, out var column))
            {
                errors.Add(Problem(table, metadataKey, columnName, "column does not exist"));
                return;
            }

            if (!string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
            {
                errors.Add(Problem(table, metadataKey, columnName,
                    $"column '{column.ColumnName}' is field-encrypted ('{MetadataKeys.Crypto.Encrypt}'); feed content must use an unencrypted column"));
            }
        }

        private static bool TryGetSchemaColumn(IDbTable table, string name, out ColumnDto column)
            => table.ColumnLookup.TryGetValue(name, out column!) || table.GraphQlLookup.TryGetValue(name, out column!);

        private static void ValidateCrypto(IDbTable table, ColumnDto column, List<string> errors)
        {
            var algorithm = column.GetMetadataValue(MetadataKeys.Crypto.Encrypt);
            var keyRef = column.GetMetadataValue(MetadataKeys.Crypto.KeyRef);
            var mask = column.GetMetadataValue(MetadataKeys.Crypto.Mask);
            var blindIndex = column.GetMetadataValue(MetadataKeys.Crypto.BlindIndex);

            var columnRef = $"{table.TableSchema}.{table.DbName}.{column.ColumnName}";
            var encryptOptedIn = !string.IsNullOrWhiteSpace(algorithm);

            // key-ref / mask / blind-index only make sense on an encrypted column; a
            // stray one without encrypt is a misconfiguration that silently does nothing.
            if (!encryptOptedIn)
            {
                foreach (var (key, value) in new[]
                {
                    (MetadataKeys.Crypto.KeyRef, keyRef),
                    (MetadataKeys.Crypto.Mask, mask),
                    (MetadataKeys.Crypto.BlindIndex, blindIndex),
                    (MetadataKeys.Crypto.UnmaskRole, column.GetMetadataValue(MetadataKeys.Crypto.UnmaskRole)),
                })
                {
                    if (!string.IsNullOrWhiteSpace(value))
                        errors.Add(
                            $"  {columnRef} [{key}]: set without '{MetadataKeys.Crypto.Encrypt}'; " +
                            "encryption metadata has no effect on a column that is not encrypted.");
                }
                return;
            }

            if (!MetadataKeys.Crypto.Algorithms.Contains(algorithm!))
                errors.Add(Problem(table, MetadataKeys.Crypto.Encrypt, algorithm,
                    $"unsupported encryption algorithm (expected one of {string.Join(", ", MetadataKeys.Crypto.Algorithms)})"));

            // key-ref is required, and must parse to a recognized provider:id.
            if (string.IsNullOrWhiteSpace(keyRef))
                errors.Add(
                    $"  {columnRef} [{MetadataKeys.Crypto.KeyRef}]: an encrypted column requires a key-ref " +
                    $"(e.g. 'kms:pii' or 'config:pii').");
            else if (!BifrostQL.Core.Crypto.KeyRef.TryParse(keyRef, out _, out var keyRefError))
                errors.Add(Problem(table, MetadataKeys.Crypto.KeyRef, keyRef, keyRefError!));

            if (!string.IsNullOrWhiteSpace(mask) && !MetadataKeys.Crypto.MaskModes.Contains(mask))
                errors.Add(Problem(table, MetadataKeys.Crypto.Mask, mask,
                    $"unrecognized mask mode (expected one of {string.Join(", ", MetadataKeys.Crypto.MaskModes)})"));

            if (!string.IsNullOrWhiteSpace(blindIndex) && !DbColumnExists(table, blindIndex))
                errors.Add(Problem(table, MetadataKeys.Crypto.BlindIndex, blindIndex,
                    "blind-index names a column that does not exist on the table"));
            else if (!string.IsNullOrWhiteSpace(blindIndex)
                     && column.IsNullable
                     && table.ColumnLookup.TryGetValue(blindIndex!, out var blindIndexColumn)
                     && !blindIndexColumn.IsNullable)
                errors.Add(Problem(table, MetadataKeys.Crypto.BlindIndex, blindIndex,
                    $"blind-index column '{blindIndex}' is NOT NULL but its encrypted source " +
                    $"'{column.ColumnName}' is nullable; a write that leaves the source NULL computes no " +
                    "token, and the blind-index column is server-derived (excluded from mutation inputs), " +
                    "so the INSERT would fail at the database. Make the blind-index column nullable or the " +
                    "source column NOT NULL."));
        }

        /// <summary>
        /// A <c>blind-index</c> column holds the token of one encrypted column. Two sources
        /// naming the same one would overwrite each other's token on every write.
        /// </summary>
        private static void ValidateBlindIndexesAreSeparate(IDbTable table, List<string> errors)
        {
            var shared = table.Columns
                .Where(Modules.Crypto.EncryptOnWriteMutationTransformer.IsEncrypted)
                .Select(c => (c.ColumnName, Index: c.GetMetadataValue(MetadataKeys.Crypto.BlindIndex)?.Trim()))
                .Where(c => !string.IsNullOrEmpty(c.Index))
                .GroupBy(c => c.Index!, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1);
            foreach (var group in shared)
                errors.Add(Problem(table, MetadataKeys.Crypto.BlindIndex, group.Key,
                    $"columns {string.Join(", ", group.Select(c => $"'{c.ColumnName}'"))} name the same blind-index column; " +
                    "it holds the token of one encrypted column, so give each its own"));
        }

        /// <summary>
        /// Fail-fast validation for the Prometheus business-metric contract
        /// (<c>metric-*</c>). A metric is exported over an operational wire, so every
        /// structural assumption the later collection query and exposition endpoint will
        /// make must hold at model load: a valid metric name, count/sum sources that name
        /// existing (and, for sum, numeric) columns, label columns that exist and are NOT
        /// field-encrypted (labels are cleartext exposition — an encrypted label would
        /// leak the very value encryption protects), a tenant-scoped table that has
        /// explicitly chosen a scrape-security mode rather than exporting an ambient
        /// cross-tenant aggregate, and no two metrics colliding on the same exported
        /// series (name + label set). Reuses <see cref="PrometheusMetricConfig.FromTable"/>
        /// so validation cannot drift from the runtime parse.
        /// </summary>
        private static void ValidatePrometheusMetrics(IDbModel model, List<string> errors)
        {
            var configs = new List<(IDbTable Table, PrometheusMetricConfig Config)>();

            foreach (var table in model.Tables)
            {
                PrometheusMetricConfig config;
                try
                {
                    config = PrometheusMetricConfig.FromTable(table);
                }
                catch (Exception ex)
                {
                    // Structural parse error (empty/invalid name, empty source, bad token,
                    // label normalization collision), attributed to the metric-name key.
                    errors.Add(Problem(table, MetadataKeys.Metrics.Name,
                        table.GetMetadataValue(MetadataKeys.Metrics.Name), ex.Message));
                    continue;
                }

                if (!config.DeclaresMetric)
                {
                    // metric-help/count/sum/labels/... without metric-name declare nothing:
                    // the author believes a metric is exported and none is.
                    foreach (var key in new[]
                    {
                        MetadataKeys.Metrics.Help, MetadataKeys.Metrics.Count, MetadataKeys.Metrics.Sum,
                        MetadataKeys.Metrics.Labels, MetadataKeys.Metrics.MaxCardinality,
                        MetadataKeys.Metrics.SecurityMode,
                    })
                    {
                        var value = table.GetMetadataValue(key);
                        if (!string.IsNullOrWhiteSpace(value))
                            errors.Add(Problem(table, key, value,
                                $"set without '{MetadataKeys.Metrics.Name}'; the table declares no metric, " +
                                "so this key has no effect."));
                    }
                    continue;
                }

                configs.Add((table, config));

                // metric-count naming a column is a per-column COUNT(column) the grouped
                // Prometheus aggregate cannot express (PrometheusMetricPlanner refuses it), so a
                // config that loaded would fail every scrape. Refuse it here instead.
                if (config.CountColumn != null)
                    errors.Add(Problem(table, MetadataKeys.Metrics.Count, config.CountColumn,
                        $"metric-count supports only '{MetadataKeys.Metrics.CountAll}' (COUNT(*)); counting the " +
                        "non-null values of one column is not supported. Use " +
                        $"'{MetadataKeys.Metrics.Count}: {MetadataKeys.Metrics.CountAll}'."));

                // metric-sum must name an existing, numeric column.
                if (config.SumColumn != null)
                {
                    if (!table.ColumnLookup.TryGetValue(config.SumColumn, out var sumColumn))
                        errors.Add(Problem(table, MetadataKeys.Metrics.Sum, config.SumColumn,
                            "metric-sum names a column that does not exist; there is nothing to sum"));
                    else if (!MetadataKeys.Metrics.NumericColumnTypes.Contains(
                                 Utils.StringNormalizer.NormalizeType(sumColumn.DataType)))
                        errors.Add(Problem(table, MetadataKeys.Metrics.Sum, config.SumColumn,
                            $"column '{sumColumn.ColumnName}' has type '{sumColumn.DataType}'; a " +
                            $"'{MetadataKeys.Metrics.Sum}' source must be numeric."));
                }

                // Each label column must exist and must NOT be field-encrypted — a metric
                // label is cleartext exposition, so labeling by an encrypted column would
                // publish the plaintext the encryption exists to protect.
                foreach (var label in config.Labels)
                {
                    if (!table.ColumnLookup.TryGetValue(label, out var labelColumn))
                    {
                        errors.Add(Problem(table, MetadataKeys.Metrics.Labels, label,
                            "metric-labels names a column that does not exist"));
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(labelColumn.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
                        errors.Add(Problem(table, MetadataKeys.Metrics.Labels, label,
                            $"column '{labelColumn.ColumnName}' is field-encrypted " +
                            $"('{MetadataKeys.Crypto.Encrypt}'); a metric label is cleartext exposition and " +
                            "must not expose an encrypted column. Remove the label or use an unencrypted column."));
                }

                // A row-scoped table must EXPLICITLY choose a scrape-security mode: a metric
                // that aggregates across partitions without a chosen mode would export an
                // ambient cross-tenant total (slice 3 enforces the mode at scrape time).
                //
                // Row scoping has two spellings and BOTH narrow rows from the caller's
                // identity, which a scrape does not have. Checking only the tenant spelling
                // let a policy-row-scoped metric load with no declared mode.
                var tenantColumn = table.GetMetadataValue(MetadataKeys.Security.TenantFilter);
                var scoping = !string.IsNullOrWhiteSpace(tenantColumn)
                    ? $"tenant-filtered ('{MetadataKeys.Security.TenantFilter}')"
                    : HasPolicyRowScoping(table)
                        ? $"policy row-scoped ('{MetadataKeys.Policy.RowScope}')"
                        : null;
                if (scoping is not null && config.SecurityMode is null)
                    errors.Add(Problem(table, MetadataKeys.Metrics.Name, config.MetricName,
                        $"table is {scoping} but declares a metric " +
                        $"without an explicit '{MetadataKeys.Metrics.SecurityMode}' " +
                        $"({string.Join(", ", MetadataKeys.Metrics.SecurityModes)}); a row-scoped metric with " +
                        "no chosen mode would export an ambient cross-tenant aggregate."));
            }

            // Two metrics that produce the same exported series (name + label set) would
            // clobber each other on the exposition wire — a duplicate-series collision.
            foreach (var group in configs.GroupBy(c => c.Config.SeriesKey, StringComparer.Ordinal))
            {
                var members = group.ToArray();
                if (members.Length < 2)
                    continue;

                var names = string.Join(", ", members.Select(m => $"{m.Table.TableSchema}.{m.Table.DbName}"));
                errors.Add(Problem(members[0].Table, MetadataKeys.Metrics.Name, members[0].Config.MetricName,
                    $"produces the same metric series (name + label set) as {names}; duplicate series would " +
                    "collide on the exposition wire. Rename one metric or give it a distinct label set."));
            }
        }

        /// <summary>
        /// Fail-fast validation for the LDAP directory mapping contract (<c>ldap-*</c>). A
        /// misconfiguration must be caught at model load, before a listener is ever opened: an
        /// invalid or non-unique DN template, a naming/attribute/credential column that does not
        /// exist, an attribute mapped onto a column whose type is incompatible with the
        /// attribute's LDAP syntax, a group-membership relationship that names no relationship,
        /// is composite (explicitly unsupported), or points at a non-mapped table,
        /// and — the security crux, enforced in the parser — a credential (password-hash) column
        /// exposed as a returned attribute. Reuses <see cref="LdapMappingConfig.FromTable"/> so
        /// validation cannot drift from the runtime parse.
        /// </summary>
        private static void ValidateLdap(IDbModel model, List<string> errors)
        {
            var mapped = new List<(IDbTable Table, LdapMappingConfig Config)>();

            foreach (var table in model.Tables)
            {
                LdapMappingConfig config;
                try
                {
                    config = LdapMappingConfig.FromTable(table);
                }
                catch (Exception ex)
                {
                    var key = FirstPresentLdapKey(table);
                    errors.Add(Problem(table, key, table.GetMetadataValue(key), ex.Message));
                    continue;
                }

                if (config.IsMapped)
                {
                    mapped.Add((table, config));
                    continue;
                }

                // ldap-dn-template / ldap-attributes / ldap-credential / ldap-member without
                // ldap-object-class map nothing: the author believes the table is a directory
                // entry and it is not.
                foreach (var key in new[]
                {
                    MetadataKeys.Ldap.DnTemplate, MetadataKeys.Ldap.Attributes,
                    MetadataKeys.Ldap.Credential, MetadataKeys.Ldap.Member,
                })
                {
                    var value = table.GetMetadataValue(key);
                    if (!string.IsNullOrWhiteSpace(value))
                        errors.Add(Problem(table, key, value,
                            $"set without '{MetadataKeys.Ldap.ObjectClass}'; the table publishes no directory " +
                            "entry, so this key has no effect."));
                }
            }

            if (mapped.Count == 0)
                return; // LDAP not in use — a model-level base DN is simply unused.

            // A mapped directory must be rooted somewhere.
            var baseDn = model.GetMetadataValue(MetadataKeys.Ldap.BaseDn);
            if (string.IsNullOrWhiteSpace(baseDn))
                errors.Add(
                    $"  :root [{MetadataKeys.Ldap.BaseDn}]: {mapped.Count} table(s) map to LDAP but no base DN " +
                    "is configured; the directory has nowhere to root its entries.");
            // The same RFC 4514 parse LdapDirectoryIndex.Build roots the directory with, so an
            // escaped base DN ('o=Acme\, Inc') loads and one the listener would refuse does not.
            else if (LdapDn.CanonicalKey(baseDn) is null)
                errors.Add(
                    $"  :root [{MetadataKeys.Ldap.BaseDn}]: '{baseDn}' is not a valid DN " +
                    "(expected a comma-separated chain of 'attribute=value', e.g. 'dc=example,dc=com').");

            // Two tables whose entries would share a DN namespace (same normalized template)
            // would produce overlapping/ambiguous DNs; reject the collision at model load.
            foreach (var group in mapped.GroupBy(m => m.Config.NormalizedDnTemplate, StringComparer.Ordinal))
            {
                var members = group.ToArray();
                if (members.Length < 2)
                    continue;

                var names = string.Join(", ", members.Select(m => $"{m.Table.TableSchema}.{m.Table.DbName}"));
                errors.Add(Problem(members[0].Table, MetadataKeys.Ldap.DnTemplate, members[0].Config.DnTemplate,
                    $"produces the same DN namespace as {names}; two tables cannot publish entries under the same " +
                    "DN template. Give each a distinct DN template."));
            }

            foreach (var (table, config) in mapped)
            {
                if (!DbColumnExists(table, config.NamingColumn!))
                    errors.Add(Problem(table, MetadataKeys.Ldap.DnTemplate, config.NamingColumn,
                        "the DN template's naming column does not exist on the table"));

                foreach (var attribute in config.Attributes)
                    ValidateLdapAttribute(table, attribute, errors);

                if (config.CredentialColumn != null && !DbColumnExists(table, config.CredentialColumn))
                    errors.Add(Problem(table, MetadataKeys.Ldap.Credential, config.CredentialColumn,
                        "the credential column does not exist on the table"));

                if (config.MemberRelationship != null)
                    ValidateLdapMembership(table, config.MemberRelationship, errors);
            }
        }

        // Each returned attribute must name an existing column whose type is compatible with the
        // attribute's LDAP syntax. A well-known attribute (uid/cn/mail/uidNumber/...) carries a
        // required syntax class; mapping it onto a column of a different class (e.g. a text
        // attribute onto an integer column) would emit values the syntax cannot represent, so it
        // is rejected. A custom (unregistered) attribute has no syntax constraint.
        private static void ValidateLdapAttribute(IDbTable table, LdapAttributeMapping attribute, List<string> errors)
        {
            if (!table.ColumnLookup.TryGetValue(attribute.Column, out var column))
            {
                errors.Add(Problem(table, MetadataKeys.Ldap.Attributes, attribute.Column,
                    $"attribute '{attribute.Attribute}' maps to a column that does not exist on the table"));
                return;
            }

            if (!LdapMappingConfig.WellKnownAttributeSyntax.TryGetValue(attribute.Attribute, out var required))
                return; // Custom attribute — no syntax requirement.

            var actual = LdapMappingConfig.ColumnSyntax(column.DataType);
            if (actual != required)
                errors.Add(Problem(table, MetadataKeys.Ldap.Attributes, attribute.Column,
                    $"attribute '{attribute.Attribute}' requires LDAP syntax {required}, but column " +
                    $"'{column.ColumnName}' has type '{column.DataType}' (syntax {actual}); the column type is " +
                    "incompatible with the attribute's syntax."));
        }

        // The group-membership relationship must name a real to-many relationship (a multi-link
        // or a many-to-many) whose target table is itself LDAP-mapped, so a member DN can be
        // constructed. A composite-key relationship is explicitly unsupported —
        // rejected by name rather than silently taking the first key column.
        private static void ValidateLdapMembership(IDbTable table, string relationship, List<string> errors)
        {
            if (table.MultiLinks.TryGetValue(relationship, out var multiLink))
            {
                if (multiLink.IsComposite)
                {
                    errors.Add(Problem(table, MetadataKeys.Ldap.Member, relationship,
                        "names a composite-key relationship; composite group-membership relationships are not " +
                        "supported. Use a single-column relationship."));
                    return;
                }
                RequireMappedMemberTarget(table, relationship, multiLink.ChildTable, errors);
                return;
            }

            if (table.ManyToManyLinks.TryGetValue(relationship, out var m2mLink))
            {
                // Same rule on the bridge: ManyToManyLink records one column per leg, so a
                // composite leg is a FIRST-COLUMN join. Membership joined on a partial key
                // matches rows agreeing on that column alone — across the tenant discriminator
                // the remaining columns carry — and the group would publish member DNs naming
                // FOREIGN entries. Rejected by name, never silently narrowed.
                if (m2mLink.IsComposite)
                {
                    errors.Add(Problem(table, MetadataKeys.Ldap.Member, relationship,
                        "names a composite-key many-to-many relationship; composite group-membership " +
                        "relationships are not supported. Use a single-column relationship."));
                    return;
                }
                RequireMappedMemberTarget(table, relationship, m2mLink.TargetTable, errors);
                return;
            }

            if (table.SingleLinks.ContainsKey(relationship))
            {
                errors.Add(Problem(table, MetadataKeys.Ldap.Member, relationship,
                    "names a to-one relationship; group membership requires a to-many relationship " +
                    "(a multi-link or a many-to-many)."));
                return;
            }

            errors.Add(Problem(table, MetadataKeys.Ldap.Member, relationship,
                "does not name a known relationship on the table"));
        }

        private static void RequireMappedMemberTarget(
            IDbTable table, string relationship, IDbTable target, List<string> errors)
        {
            // A target whose own mapping does not parse is reported by the per-table LDAP pass;
            // throwing here would replace the combined list with that one message.
            if (TryReadLdapMapping(target) is { IsMapped: false })
                errors.Add(Problem(table, MetadataKeys.Ldap.Member, relationship,
                    $"the membership target table '{target.TableSchema}.{target.DbName}' is not LDAP-mapped " +
                    $"(no '{MetadataKeys.Ldap.ObjectClass}'); a member DN cannot be constructed for an unmapped table."));
        }

        private static string FirstPresentLdapKey(IDbTable table)
        {
            var keys = new[]
            {
                MetadataKeys.Ldap.ObjectClass,
                MetadataKeys.Ldap.DnTemplate,
                MetadataKeys.Ldap.Attributes,
                MetadataKeys.Ldap.Credential,
                MetadataKeys.Ldap.Member,
            };
            return keys.FirstOrDefault(table.Metadata.ContainsKey) ?? MetadataKeys.Ldap.ObjectClass;
        }

        /// <summary>
        /// <c>state-audit</c> on <c>:root</c>: its mode must be readable even when no table has a
        /// state machine, and its table or columns need some table that writes in the transaction.
        /// </summary>
        private static void ValidateRootStateAudit(IDbModel model, List<string> errors)
        {
            var mode = model.GetMetadataValue(MetadataKeys.StateMachine.Audit);
            bool inTransaction;
            try
            {
                inTransaction = Modules.StateAudit.StateAuditConfig.ParseMode(mode);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add($"  :root [{MetadataKeys.StateMachine.Audit}]: '{mode}' - {ex.Message}");
                return;
            }
            if (inTransaction || model.Tables.Any(WritesStateAuditInTransaction))
                return;
            foreach (var key in new[] { MetadataKeys.StateMachine.AuditTable, MetadataKeys.StateMachine.AuditColumns })
                if (model.GetMetadataValue(key) is { } value)
                    errors.Add($"  :root [{key}]: '{value}' - {NoInTransactionAudit}");
        }

        private const string NoInTransactionAudit =
            $"has no effect without '{MetadataKeys.StateMachine.Audit}: {MetadataKeys.StateMachine.AuditInTransaction}'";

        private static bool WritesStateAuditInTransaction(IDbTable table)
        {
            try { return Modules.StateAudit.StateAuditConfig.For(table).InTransaction; }
            catch (InvalidOperationException) { return true; } // Reported by ValidateStateAudit.
        }

        /// <summary>
        /// <c>state-audit</c> on a table, read by the writer's own function
        /// (<see cref="Modules.StateAudit.StateAuditConfig.For"/>). An in-transaction audit whose
        /// row cannot be written refuses every transition, so what can be known at load is refused
        /// there: the audit table, each listed column, and a required column nothing fills.
        /// </summary>
        private static void ValidateStateAudit(IDbModel model, IDbTable table, List<string> errors)
        {
            const string auditKey = MetadataKeys.StateMachine.Audit;
            if (table.GetMetadataValue(MetadataKeys.StateMachine.StateColumn) is null)
            {
                foreach (var key in MetadataKeys.StateMachine.AuditKeys)
                    if (table.GetMetadataValue(key) is { } value)
                        errors.Add(Problem(table, key, value, "the table has no state machine"));
                return;
            }

            Modules.StateAudit.StateAuditConfig audit;
            try
            {
                audit = Modules.StateAudit.StateAuditConfig.For(table);
            }
            catch (Exception ex)
            {
                // A state machine that cannot be read is ValidateStateMachine's to report.
                if (WritesStateMachine(table))
                    errors.Add(Problem(table, auditKey, table.GetMetadataValue(auditKey), ex.Message));
                return;
            }

            if (!audit.InTransaction)
            {
                // A value that equals :root's was stamped from it, and :root is checked on its own.
                foreach (var key in new[] { MetadataKeys.StateMachine.AuditTable, MetadataKeys.StateMachine.AuditColumns })
                    if (table.GetMetadataValue(key) is { } value && value != model.GetMetadataValue(key))
                        errors.Add(Problem(table, key, value, NoInTransactionAudit));
                return;
            }

            if (audit.FindTarget(model) is not { } target)
            {
                errors.Add(Problem(table, MetadataKeys.StateMachine.AuditTable, audit.TargetName, "the audit table does not exist"));
                return;
            }
            if (ReferenceEquals(target, table))
            {
                errors.Add(Problem(table, MetadataKeys.StateMachine.AuditTable, audit.TargetName, "a table cannot be its own audit table"));
                return;
            }

            foreach (var (field, name) in audit.Columns)
            {
                var problem = !target.ColumnLookup.TryGetValue(name, out var column) ? "does not exist"
                    : column.IsIdentity || column.IsComputed ? "is filled by the database"
                    : Modules.Crypto.EncryptOnWriteMutationTransformer.IsEncrypted(column) ? "is encrypted, and the audit row is written as plain text"
                    : null;
                if (problem is not null)
                    errors.Add(Problem(table, MetadataKeys.StateMachine.AuditColumns, $"{field}={name}",
                        $"the column {problem} on '{audit.TargetName}'"));
            }
            foreach (var column in target.Columns)
                if (column.RequiresInsertValue && !audit.Columns.Values.Contains(column.ColumnName, StringComparer.OrdinalIgnoreCase))
                    errors.Add(Problem(table, MetadataKeys.StateMachine.AuditColumns, column.ColumnName,
                        $"'{audit.TargetName}' requires a value for the column and no audit field fills it"));
        }

        private static bool WritesStateMachine(IDbTable table)
        {
            try { return StateMachineConfigCollector.FromTable(table) is not null; }
            catch (Exception) { return false; }
        }

        private static void ValidateStateMachine(IDbModel model, IDbTable table, List<string> errors)
        {
            StateMachineDefinition? definition;
            try
            {
                definition = StateMachineConfigCollector.FromTable(table);
            }
            catch (StateMachineConfigException ex)
            {
                errors.Add(Problem(table, ex.Key, ex.Value, ex.Reason));
                return;
            }

            if (definition == null)
                return;

            if (!DbColumnExists(table, definition.StateColumn))
                errors.Add(Problem(table, MetadataKeys.StateMachine.StateColumn, definition.StateColumn, "state column does not exist"));

            ValidateTransitionActors(model, table, definition, errors);

            foreach (var transition in definition.Transitions)
            {
                foreach (var authorColumn in transition.DistinctActorColumns)
                {
                    if (!DbColumnExists(table, authorColumn))
                    {
                        errors.Add(Problem(table, MetadataKeys.StateMachine.TransitionNotBy, authorColumn,
                            "author column does not exist"));
                        continue;
                    }
                    // A transition-actors column names everyone who moved the row into the state
                    // it records, so it answers only for a transition out of that state.
                    if (definition.RecordIn(authorColumn) is { } record)
                    {
                        if (!string.Equals(record.State, transition.From, StringComparison.OrdinalIgnoreCase))
                            errors.Add(Problem(table, MetadataKeys.StateMachine.TransitionNotBy, authorColumn,
                                $"'{MetadataKeys.StateMachine.TransitionActors}' column records state '{record.State}', " +
                                $"not the from state of {transition.From}->{transition.To}"));
                        continue;
                    }
                    // Otherwise the author must be server-stamped once, on insert. An unstamped
                    // column is client-written, so the author could name someone else and approve
                    // their own row; updated-by is rewritten by every later editor, so it names the
                    // last editor, not the author.
                    if (!table.ColumnLookup[authorColumn]
                             .CompareMetadata(MetadataKeys.AutoPopulate.Marker, MetadataKeys.AutoPopulate.CreatedBy))
                        errors.Add(Problem(table, MetadataKeys.StateMachine.TransitionNotBy, authorColumn,
                            "author column must declare populate: created-by, or be a " +
                            $"'{MetadataKeys.StateMachine.TransitionActors}' column recording the transition's from state"));
                }
            }
        }

        /// <summary>
        /// A <c>transition-actors</c> column holds what BifrostQL alone records. It must exist, be
        /// nullable with no default (a default would pass off a row nobody recorded as recorded),
        /// be no key, state or populate-stamped column, and the model must name the actor claim.
        /// </summary>
        private static void ValidateTransitionActors(
            IDbModel model, IDbTable table, StateMachineDefinition definition, List<string> errors)
        {
            if (definition.ActorRecords.Count == 0)
                return;
            var key = MetadataKeys.StateMachine.TransitionActors;
            if (!AuditMutationTransformer.HasActorSource(model))
                errors.Add(Problem(table, key, table.GetMetadataValue(key),
                    $"the model must name '{MetadataKeys.Audit.UserKey}' so the actors can be recorded"));
            foreach (var record in definition.ActorRecords)
            {
                if (!table.ColumnLookup.TryGetValue(record.Column, out var column))
                {
                    errors.Add(Problem(table, key, record.Column, "column does not exist"));
                    continue;
                }
                if (!column.IsNullable)
                    errors.Add(Problem(table, key, record.Column, "column must be nullable: null marks a row whose actors are unknown"));
                if (column.HasDefault)
                    errors.Add(Problem(table, key, record.Column,
                        "column must have no database default: a default would read as a record nobody made"));
                if (column.IsPrimaryKey
                    || string.Equals(column.ColumnName, definition.StateColumn, StringComparison.OrdinalIgnoreCase)
                    || !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker)))
                    errors.Add(Problem(table, key, record.Column,
                        "column must be its own: not a key, the state column or a populate column"));
            }
        }

        /// <summary>
        /// For computed-column dependencies only. Mirrors runtime dependency resolution
        /// (<see cref="ComputedColumnDefinition.ResolveDependencyColumn"/>): a reference is
        /// valid if it matches either a GraphQL name or a DB column name.
        /// </summary>
        private static bool ColumnExists(IDbTable table, string name)
            => !string.IsNullOrWhiteSpace(name)
               && (table.GraphQlLookup.ContainsKey(name) || table.ColumnLookup.ContainsKey(name));

        /// <summary>
        /// For tenant-filter / soft-delete / auto-filter / state-machine column
        /// references. These resolve at runtime through <c>ColumnLookup</c> ONLY (the DB
        /// name) — e.g. <c>SingleColumnFilterTransformerBase</c>, <c>MutationTransformerBase</c>,
        /// <c>AutoFilterTransformer</c>, and the state-column SQL paths. A GraphQL-only
        /// name would pass a dual lookup yet fail at runtime, so it must be rejected here.
        /// <c>ColumnLookup</c> is OrdinalIgnoreCase, so DB names match case-insensitively.
        /// </summary>
        private static bool DbColumnExists(IDbTable table, string name)
            => !string.IsNullOrWhiteSpace(name) && table.ColumnLookup.ContainsKey(name);

        /// <summary>
        /// Whether the table's ROWS are narrowed by a policy derived from the caller's
        /// identity. Deliberately narrower than <c>TablePolicy.HasPolicy</c>, which is also
        /// true for a purely column-level restriction such as <c>policy-read-deny</c>: a
        /// column policy hides a field but never partitions rows, so an aggregate over it
        /// carries no cross-tenant exposure and must not be forced to declare a mode.
        /// Rejecting those here would refuse the whole model at load — taking down every
        /// other metric with it — where the scrape-time resolver only drops one series.
        /// An unparseable policy counts as scoped: it cannot be shown to be safe.
        /// </summary>
        private static bool HasPolicyRowScoping(IDbTable table)
        {
            try
            {
                return PolicyConfigCollector.FromTable(table).RowScopeExpression is not null;
            }
            catch
            {
                return true;
            }
        }

        // The runtime parses throw InvalidOperationException on bad metadata. ValidatePolicy and
        // ValidateLdap already report that table's problem; a later pass that needs the parsed
        // config skips the table instead of throwing past the combined error list.
        private static Auth.TablePolicy? TryReadPolicy(IDbTable table)
        {
            try { return PolicyConfigCollector.FromTable(table); }
            catch (InvalidOperationException) { return null; }
        }

        private static LdapMappingConfig? TryReadLdapMapping(IDbTable table)
        {
            try { return LdapMappingConfig.FromTable(table); }
            catch (InvalidOperationException) { return null; }
        }

        /// <summary>
        /// Configurations that load and are enforced as documented, but whose effect is easy
        /// to misread: today, a table that carries policy keys but no <c>policy-actions</c>.
        /// Its allow-list is empty, so every non-admin caller is denied every action and the
        /// table drops out of their schema. That is the documented semantics (a column-deny
        /// table with no actions is deny-all) and is never relaxed here; the advisory only
        /// says why the table vanished. A table whose only policy is <c>policy-default:
        /// deny</c> is deliberate and gets none. A hidden table whose <c>tenant-filter</c> names a
        /// column it does not have gets one too: a wildcard rule may do that on purpose, a
        /// misspelt column does not. Logged at Warning by
        /// <c>DbModelLoader.BuildModel</c>.
        /// </summary>
        internal static IReadOnlyList<string> PolicyAdvisories(IDbModel model)
        {
            var advisories = new List<string>();
            foreach (var table in model.Tables)
            {
                Auth.TablePolicy policy;
                try
                {
                    policy = Auth.PolicyConfigCollector.FromTable(table);
                }
                catch (Exception)
                {
                    continue; // Validate reports a policy that does not parse.
                }
                if (policy.AllowedActions.Count > 0)
                    continue;

                var keys = new List<string>();
                if (policy.ReadDenyColumns.Count > 0) keys.Add(MetadataKeys.Policy.ReadDeny);
                if (policy.WriteDenyColumns.Count > 0) keys.Add(MetadataKeys.Policy.WriteDeny);
                if (policy.RowScopeExpression is not null) keys.Add(MetadataKeys.Policy.RowScope);
                if (policy.SelfDenyColumns.Count > 0) keys.Add(MetadataKeys.Policy.SelfDeny);
                if (policy.WriteRequires.Count > 0) keys.Add(MetadataKeys.Policy.WriteRequires);
                if (policy.WritableValues.Count > 0) keys.Add(MetadataKeys.Policy.WritableValues);
                if (policy.ReadRequires.Count > 0) keys.Add(MetadataKeys.Policy.ReadRequires);
                if (keys.Count == 0)
                    continue;

                var name = $"{table.TableSchema}.{table.DbName}";
                advisories.Add(
                    $"{name} sets {string.Join(", ", keys)} but no {MetadataKeys.Policy.Actions}, " +
                    "so its action allow-list is empty: every non-admin caller is denied every action and the table is " +
                    "hidden from their schema. To keep access, list the actions, e.g. " +
                    $"'{name} {{ {MetadataKeys.Policy.Actions}: read,create,update,delete }}'.");
            }
            foreach (var table in model.HiddenTables)
            {
                var column = table.GetMetadataValue(MetadataKeys.Security.TenantFilter);
                if (!string.IsNullOrWhiteSpace(column) && !table.ColumnLookup.ContainsKey(column))
                    advisories.Add(
                        $"{table.TableSchema}.{table.DbName} is hidden and its {MetadataKeys.Security.TenantFilter} names " +
                        $"'{column}', a column it does not have, so writes that reference its rows get no tenant check. " +
                        "If the table has a tenant column, correct the name.");
            }
            return advisories;
        }

        /// <summary>
        /// The <c>ON DELETE CASCADE</c> keys through which a purge removes rows the model does not know, so their
        /// change history and undo records, and those of the rows below them, stay. Empty for a model that keeps
        /// neither. Logged at Warning by <c>DbModelLoader.BuildModel</c>.
        /// </summary>
        internal static IReadOnlyList<string> RetentionCascadeAdvisories(IDbModel model)
        {
            if (model is not DbModel { UnfollowedCascades: { Count: > 0 } unfollowed })
                return Array.Empty<string>();
            var tables = model.Tables.Concat(model.HiddenTables).ToList();
            if (!tables.Any(Modules.Retention.RetentionCascades.IsTracked))
                return Array.Empty<string>();

            var reached = tables.Where(Modules.Retention.RetentionCascades.IsErasedFrom)
                .Select(table => (Purged: table, Tables: Modules.Retention.RetentionCascades.Reached(table))).ToList();
            var advisories = new List<string>();
            foreach (var key in unfollowed)
            {
                // A child the model does have, with a column it does not, matters only where its rows' values are kept.
                if (Named(key.ChildTableSchema, key.ChildTableName) is { } child
                    && !Modules.Retention.RetentionCascades.Reached(child).Any(Modules.Retention.RetentionCascades.IsTracked))
                    continue;
                var parent = Named(key.ParentTableSchema, key.ParentTableName);
                var purged = reached.Where(entry => parent is not null && entry.Tables.Contains(parent))
                    .Select(entry => $"{entry.Purged.TableSchema}.{entry.Purged.DbName}").ToList();
                if (purged.Count > 0)
                    advisories.Add(
                        $"a retention purge of {string.Join(", ", purged)} also removes rows of " +
                        $"{key.ChildTableSchema}.{key.ChildTableName}, through the foreign key '{key.ConstraintName}' (ON DELETE CASCADE), " +
                        "but the model does not have that table or one of the key's columns. The change history and undo records of those " +
                        "rows, and of rows removed with them, are not erased. If the table is in this database, let the server's login read it.");
            }
            return advisories;

            IDbTable? Named(string schema, string name) => tables.FirstOrDefault(table =>
                string.Equals(table.TableSchema, schema, StringComparison.OrdinalIgnoreCase)
                && string.Equals(table.DbName, name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// The file columns whose uploads, and the folder columns whose listings, cannot work: no bucket is
        /// configured for them, or their bucket's provider is not registered. An advisory and not an error:
        /// the rest of such a model works, hosts run with it, and a host may give a
        /// <see cref="FileStorageService"/> of its own a bucket or a provider the model does not know.
        /// Logged at Warning by <c>DbModelLoader.BuildModel</c>.
        /// </summary>
        internal static IReadOnlyList<string> FileStorageAdvisories(IDbModel model)
        {
            var advisories = new List<string>();
            var storage = new FileStorageService();
            foreach (var table in model.Tables)
            {
                foreach (var column in table.Columns.Where(FileStorageService.IsFileColumn))
                {
                    var bucket = storage.GetBucketConfig(table, column, model);
                    Check(table, column.ColumnName, bucket?.BucketName, bucket?.ProviderType, "file column", "uploads to it fail");
                }
                foreach (var folder in FileFolderComputedColumnCollector.FromTable(table))
                {
                    var provider = folder.ExpressionOrProvider switch
                    {
                        FileFolderComputedColumnCollector.LocalProviderName => "local",
                        FileFolderComputedColumnCollector.S3ProviderName => "s3",
                        _ => null, // A provider of the host's own, which finds its store itself.
                    };
                    if (provider is null)
                        continue;
                    string bucket;
                    try { bucket = FileFolderComputedColumnProviderBase.BucketFor(table, model, folder.Options).BucketName; }
                    catch (InvalidOperationException) { continue; } // An option that does not parse is the read's own error.
                    Check(table, folder.Name, bucket, provider, "folder column", "reading it fails");
                }
            }
            return advisories;

            void Check(IDbTable table, string column, string? bucket, string? provider, string kind, string effect)
            {
                var name = $"{table.TableSchema}.{table.DbName}.{column}";
                if (string.IsNullOrWhiteSpace(bucket))
                    advisories.Add(
                        $"{name} is a {kind}, but no '{MetadataKeys.Storage.Config}' names a bucket for it, its table or ':root', " +
                        $"so {effect}. Add one, e.g. ':root {{ {MetadataKeys.Storage.Config}: `bucket:<name>;provider:local` }}'.");
                else if (!StorageProviderRegistry.IsAvailable(provider!))
                    advisories.Add(
                        $"{name} is a {kind} kept by the storage provider '{provider}', which is not registered, so {effect}. " +
                        "Correct the name, or register the provider before the host is built " +
                        "(for 's3': AwsStorageRegistration.Register() of BifrostQL.Aws).");
            }
        }

        private static string Problem(IDbTable table, string metadataKey, string? value, string reason)
            => $"  {table.TableSchema}.{table.DbName} [{metadataKey}]: '{value}' - {reason}";
    }
}
