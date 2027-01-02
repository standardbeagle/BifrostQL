using System.Data;
using System.Text;
using BifrostQL.Core.Model.AppSchema;
using BifrostQL.Core.Model.Relationships;
using BifrostQL.Core.QueryModel;
using Pluralize.NET.Core;
using static BifrostQL.Core.Schema.TableSchemaGenerator;

namespace BifrostQL.Core.Model
{

    public interface IDbModel
    {
        IReadOnlyCollection<IDbTable> Tables { get; }

        /// <summary>
        /// This endpoint's <c>visibility: hidden</c> tables. They are withheld from
        /// <see cref="Tables"/> and so from every exposed surface (GraphQL, REST, protocol
        /// adapters, chat, every client-name lookup), but they are still tables of the database,
        /// and the server-side worker that owns their lifecycle — the retention purge — has to
        /// reach them. Only an intent carrying <see cref="Resolvers.HiddenTableAccess"/> resolves
        /// one (<see cref="TryGetTableIncludingHidden"/>).
        /// </summary>
        IReadOnlyCollection<IDbTable> HiddenTables => Array.Empty<IDbTable>();

        /// <summary>
        /// The client-name rule of <see cref="TryGetTableFromClientName"/> applied over
        /// <see cref="Tables"/> AND <see cref="HiddenTables"/> together, so a bare name defined
        /// once exposed and once hidden is ambiguous rather than silently picking either. For
        /// <see cref="Resolvers.HiddenTableAccess"/> holders only; every wire-reachable lookup uses
        /// <see cref="TryGetTableFromClientName"/>.
        /// </summary>
        bool TryGetTableIncludingHidden(string clientName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
            => TryGetTableFromClientName(clientName, out table);
        IDbTable GetTableByFullGraphQlName(string fullName);

        /// <summary>
        /// Resolves a table by its bare database name. Throws when the name is defined in
        /// more than one schema (ambiguous) — use <see cref="GetTableFromDbName(string, string)"/>
        /// with the schema in that case — and when no table matches.
        /// </summary>
        IDbTable GetTableFromDbName(string tableName);

        /// <summary>
        /// Resolves a table by schema AND database name — the unambiguous lookup for callers
        /// that know the schema (e.g. an EAV meta table, whose bare name may collide with a
        /// same-named table in another schema).
        /// </summary>
        IDbTable GetTableFromDbName(string schema, string dbName);

        /// <summary>
        /// Non-throwing counterpart of <see cref="GetTableByFullGraphQlName"/> for
        /// client-reachable call sites: a miss is an expected client-shape fault, so
        /// the caller maps it onto its own sanitized error instead of catching an
        /// exception whose message embeds the queried name (protocol-adapter-security
        /// invariant 3; finding M31).
        /// </summary>
        bool TryGetTableByFullGraphQlName(string fullName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
        {
            // Same precedence as DbModel's index: an emitted GraphQL name beats any
            // table's schema-qualified alias.
            table = Tables.FirstOrDefault(t => string.Equals(t.GraphQlName, fullName, StringComparison.InvariantCultureIgnoreCase))
                ?? Tables.FirstOrDefault(t => t.MatchName(fullName));
            return table is not null;
        }

        /// <summary>
        /// Non-throwing counterpart of <see cref="GetTableFromDbName(string)"/>. Returns
        /// false on a miss AND on an ambiguous bare name: the caller cannot resolve
        /// either positively, and the fail-fast ambiguity signal stays on the throwing
        /// overload for callers that know the name must exist.
        /// </summary>
        bool TryGetTableFromDbName(string tableName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
        {
            table = null;
            foreach (var t in Tables)
            {
                if (!string.Equals(t.DbName, tableName, StringComparison.InvariantCultureIgnoreCase)) continue;
                if (table is not null)
                {
                    // Ambiguous bare name: a positive resolve is impossible.
                    table = null;
                    return false;
                }
                table = t;
            }
            return table is not null;
        }

        /// <summary>
        /// Non-throwing counterpart of <see cref="GetTableFromDbName(string, string)"/>.
        /// </summary>
        bool TryGetTableFromDbName(string schema, string dbName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
        {
            table = Tables.FirstOrDefault(t =>
                string.Equals(t.DbName, dbName, StringComparison.InvariantCultureIgnoreCase)
                && string.Equals(t.TableSchema, schema, StringComparison.InvariantCultureIgnoreCase));
            return table is not null;
        }

        /// <summary>
        /// Resolves a CLIENT-SUPPLIED table name — the single rule Core's wire-facing
        /// write entry points (mutation intents, and through them every protocol
        /// adapter write; the File*Resolvers) apply: a schema-qualified
        /// <c>schema.name</c> resolves exactly (split on the FIRST dot, so a dotted
        /// DbName is still reachable as <c>schema.dot.ted</c>);
        /// a bare name resolves only when unique across schemas. An ambiguous or
        /// unknown name returns false, and the caller maps BOTH onto the same
        /// sanitized error via <c>BifrostErrorSink.LookupMiss</c>
        /// (protocol-adapter-security invariant 3; finding M11-w).
        /// </summary>
        bool TryGetTableFromClientName(string clientName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
        {
            var dot = clientName.IndexOf('.');
            if (dot > 0 && dot < clientName.Length - 1
                && TryGetTableFromDbName(clientName[..dot], clientName[(dot + 1)..], out table))
                return true;
            return TryGetTableFromDbName(clientName, out table);
        }
        IDictionary<string, object?> Metadata { get; init; }
        string? GetMetadataValue(string property);
        bool GetMetadataBool(string property, bool defaultValue);

        /// <summary>
        /// The type mapper for converting database data types to GraphQL types.
        /// Defaults to the provider-neutral <see cref="AnsiSqlTypeMapper"/>.
        /// Dialect packages (SQL Server, PostgreSQL, MySQL, SQLite) supply their own
        /// mapper (via the connection factory) to correctly map their native types.
        /// </summary>
        ITypeMapper TypeMapper => AnsiSqlTypeMapper.Instance;

        /// <summary>
        /// The SQL dialect of the connection this model was read from, set by
        /// <see cref="BifrostQL.Model.DbModelLoader"/>. Null for a model built by hand without one; a surface
        /// that needs the dialect's answers (such as which key types it renders in SQL)
        /// fails fast on null.
        /// </summary>
        QueryModel.ISqlDialect? Dialect => null;

        /// <summary>
        /// EAV (Entity-Attribute-Value) configurations linking meta tables to parent tables.
        /// When present, the parent table's GraphQL type gets a <c>_meta: String</c> field
        /// that returns all meta rows as a JSON object.
        /// </summary>
        IReadOnlyList<EavConfig> EavConfigs => Array.Empty<EavConfig>();

        /// <summary>
        /// Enum column mappings for lookup-table enums (Approach A). When present,
        /// allows translating between database values and GraphQL enum names for
        /// columns that reference enum tables.
        /// </summary>
        BifrostQL.Core.Schema.EnumColumnMap? EnumColumns => null;
    }

    public sealed class DbModel : IDbModel
    {
        internal static readonly Pluralizer Pluralizer = new();

        // Table lookups run on the query hot path (once per query node). A linear
        // Tables scan per call is O(tables) each; these case-insensitive indexes make
        // both lookups O(1). Built lazily because Tables is assigned via object
        // initializer after construction; first-write-wins mirrors the previous
        // FirstOrDefault semantics for any duplicate keys.
        private readonly Lazy<IReadOnlyDictionary<string, IDbTable>> _byGraphQlName;
        private readonly Lazy<DbNameIndex> _byDbName;
        // Exposed + hidden tables, for HiddenTableAccess holders only. A separate index so a
        // hidden name never enters the exposed lookups.
        private readonly Lazy<DbNameIndex> _byDbNameIncludingHidden;

        public DbModel()
        {
            _byGraphQlName = new Lazy<IReadOnlyDictionary<string, IDbTable>>(BuildGraphQlNameIndex);
            _byDbName = new Lazy<DbNameIndex>(() => BuildDbNameIndex(Tables ?? Array.Empty<IDbTable>()));
            _byDbNameIncludingHidden = new Lazy<DbNameIndex>(() =>
                BuildDbNameIndex((Tables ?? Array.Empty<IDbTable>()).Concat(HiddenTables)));
        }

        /// <summary>
        /// The DbName lookup, split so a bare-name query can distinguish "not found" from
        /// "ambiguous". <see cref="Ambiguous"/> holds every DbName defined in more than one
        /// schema: a bare-name lookup cannot pick the right table for those, and silently
        /// returning either mis-targets columns, policy metadata and the write target — so
        /// <see cref="GetTableFromDbName(string)"/> fails fast on them and callers with schema
        /// context use <see cref="GetTableFromDbName(string, string)"/>.
        /// </summary>
        private sealed record DbNameIndex(
            IReadOnlyDictionary<string, IDbTable> ByBare,
            IReadOnlyDictionary<string, IDbTable> ByQualified,
            IReadOnlySet<string> Ambiguous);

        private static string QualifiedDbNameKey(string? schema, string dbName) => $"{schema}.{dbName}";

        /// <summary>
        /// The schema whose tables have no schema-qualified GraphQL alias, taken from
        /// <see cref="SchemaPrefixOptions"/> at model build (its default when prefixing is off).
        /// </summary>
        public string DefaultSchema { get; init; } = SchemaPrefixOptions.Disabled.DefaultSchema;

        /// <summary>
        /// The path of the endpoint whose <see cref="Schema.ProfileModelCache"/> built this model;
        /// null for a model built any other way. Read for what a write starts
        /// (<see cref="Workflows.WriteEndpoint"/>).
        /// </summary>
        internal string? EndpointPath { get; set; }

        /// <summary>
        /// GraphQL name → table. Every table's own <see cref="IDbTable.GraphQlName"/> (the
        /// field name the schema emits, unique after <see cref="DeduplicateTableGraphQlNames"/>)
        /// is registered first and always wins. A table outside <see cref="DefaultSchema"/> is
        /// also reachable by its schema-qualified alias <c>{schema}_{GraphQlName}</c>, but only
        /// when that alias names no emitted field and no other table's alias: otherwise
        /// <c>a.orders</c> (alias <c>a_orders</c>) would capture the root field
        /// <c>a_orders</c> that <c>public.a_orders</c> emits, and run its SQL on the wrong table.
        /// </summary>
        private IReadOnlyDictionary<string, IDbTable> BuildGraphQlNameIndex()
        {
            var tables = Tables ?? Array.Empty<IDbTable>();
            var dict = new Dictionary<string, IDbTable>(StringComparer.InvariantCultureIgnoreCase);
            foreach (var t in tables)
                dict.TryAdd(t.GraphQlName, t);

            // null marks an alias two tables share: neither gets it.
            var aliases = new Dictionary<string, IDbTable?>(StringComparer.InvariantCultureIgnoreCase);
            foreach (var t in tables)
            {
                var alias = DbTable.SchemaQualifiedGraphQlName(t.TableSchema, t.GraphQlName, DefaultSchema);
                if (alias is null || dict.ContainsKey(alias)) continue;
                aliases[alias] = aliases.ContainsKey(alias) ? null : t;
            }
            foreach (var (alias, t) in aliases)
                if (t is not null)
                    dict.Add(alias, t);
            return dict;
        }

        private static DbNameIndex BuildDbNameIndex(IEnumerable<IDbTable> tables)
        {
            var byBare = new Dictionary<string, IDbTable>(StringComparer.InvariantCultureIgnoreCase);
            var byQualified = new Dictionary<string, IDbTable>(StringComparer.InvariantCultureIgnoreCase);
            var ambiguous = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase);
            foreach (var t in tables)
            {
                // The schema-qualified key is always unambiguous.
                byQualified.TryAdd(QualifiedDbNameKey(t.TableSchema, t.DbName), t);
                // A bare DbName seen for a second distinct table (a different schema) is
                // ambiguous — record it so a bare lookup fails fast rather than binding the
                // wrong table's columns/policy. First-wins is kept only so a not-ambiguous
                // bare lookup still resolves.
                if (byBare.TryGetValue(t.DbName, out var existing))
                {
                    if (!ReferenceEquals(existing, t))
                        ambiguous.Add(t.DbName);
                }
                else
                {
                    byBare.Add(t.DbName, t);
                }
            }
            return new DbNameIndex(byBare, byQualified, ambiguous);
        }

        public IReadOnlyCollection<IDbTable> Tables { get; init; } = null!;
        public IReadOnlyCollection<IDbTable> HiddenTables { get; init; } = Array.Empty<IDbTable>();

        /// <summary>
        /// The outbox and the audit tables this model's own metadata names, hidden or served, by the
        /// name the setting gives. Their writers reach them through <see cref="ModelTableReference.Find(IDbModel, string)"/>.
        /// </summary>
        internal IReadOnlyDictionary<string, IDbTable> OwnEngineTables { get; init; } = new Dictionary<string, IDbTable>();

        /// <summary>Every table of the model that <see cref="Model.EngineTables"/> closes, with what the base rules open of it.</summary>
        internal IReadOnlyDictionary<IDbTable, EngineTableAccess> EngineTables { get; init; } = new Dictionary<IDbTable, EngineTableAccess>();

        /// <summary>The <c>ON DELETE CASCADE</c> keys that name a table or column the model does not have.</summary>
        internal IList<DbForeignKey> UnfollowedCascades { get; } = new List<DbForeignKey>();

        /// <summary>The foreign keys the model was built from, those of a hidden table too, which has no links.</summary>
        internal IReadOnlyCollection<DbForeignKey> ForeignKeys { get; private set; } = Array.Empty<DbForeignKey>();
        // Defaults to EMPTY, not null: a model built by object initializer (tests, tools) with
        // no metadata behaves as a no-metadata model — GetMetadataValue/CompareMetadata must
        // answer "absent", not NullReferenceException.
        private MetadataDictionary _metadata = new();
        public IDictionary<string, object?> Metadata { get => _metadata; init => _metadata = MetadataDictionary.ShareOrCopy(value); }
        public ITypeMapper TypeMapper { get; set; } = AnsiSqlTypeMapper.Instance;

        /// <inheritdoc />
        public QueryModel.ISqlDialect? Dialect { get; set; }
        public IReadOnlyList<EavConfig> EavConfigs { get; set; } = Array.Empty<EavConfig>();
        public BifrostQL.Core.Schema.EnumColumnMap? EnumColumns { get; set; }
        public string? GetMetadataValue(string property) => Metadata.TryGetValue(property, out var v) ? v?.ToString() : null;
        public bool GetMetadataBool(string property, bool defaultValue) => Utils.MetadataSwitch.Parse(GetMetadataValue(property), defaultValue);
        public bool CompareMetadata(string property, string value)
        {
            if (!Metadata.TryGetValue(property, out var v)) return false;
            return string.Equals(v?.ToString(), value, StringComparison.InvariantCultureIgnoreCase);
        }

        /// <summary>
        /// Searches for the table by its full graphql name
        /// </summary>
        /// <param name="fullName"></param>
        /// <returns></returns>
        public IDbTable GetTableByFullGraphQlName(string fullName)
        {
            return _byGraphQlName.Value.TryGetValue(fullName, out var table)
                ? table
                : throw new ArgumentOutOfRangeException(nameof(fullName), fullName, $"failed table lookup on graphql name: {fullName}");
        }
        public IDbTable GetTableFromDbName(string tableName)
        {
            var index = _byDbName.Value;
            // Fail fast on a name defined in two schemas: returning either silently
            // mis-targets columns, policy metadata and the write target. A caller that
            // knows the schema must use the (schema, dbName) overload.
            if (index.Ambiguous.Contains(tableName))
                throw new Resolvers.BifrostExecutionError(
                    $"Table name '{tableName}' is ambiguous: more than one schema defines a table named " +
                    $"'{tableName}'. Resolve it with the schema-qualified lookup (schema, name) rather than a bare name. " +
                    "A name in config or a workflow step is written as schema.name.");
            return index.ByBare.TryGetValue(tableName, out var table)
                ? table
                : throw new ArgumentOutOfRangeException(nameof(tableName), tableName, $"failed table lookup on db name: {tableName}");
        }

        public IDbTable GetTableFromDbName(string schema, string dbName)
        {
            return _byDbName.Value.ByQualified.TryGetValue(QualifiedDbNameKey(schema, dbName), out var table)
                ? table
                : throw new ArgumentOutOfRangeException(nameof(dbName), $"{schema}.{dbName}",
                    $"failed table lookup on qualified db name: {schema}.{dbName}");
        }

        public bool TryGetTableByFullGraphQlName(string fullName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
            => _byGraphQlName.Value.TryGetValue(fullName, out table);

        public bool TryGetTableFromDbName(string tableName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
        {
            var index = _byDbName.Value;
            if (index.Ambiguous.Contains(tableName))
            {
                table = null;
                return false;
            }
            return index.ByBare.TryGetValue(tableName, out table);
        }

        public bool TryGetTableFromDbName(string schema, string dbName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
            => _byDbName.Value.ByQualified.TryGetValue(QualifiedDbNameKey(schema, dbName), out table);

        public bool TryGetTableFromClientName(string clientName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
            => ResolveClientName(_byDbName.Value, clientName, out table);

        public bool TryGetTableIncludingHidden(string clientName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
            => ResolveClientName(_byDbNameIncludingHidden.Value, clientName, out table);

        private static bool ResolveClientName(DbNameIndex index, string clientName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDbTable? table)
        {
            var dot = clientName.IndexOf('.');
            if (dot > 0 && dot < clientName.Length - 1
                && index.ByQualified.TryGetValue(QualifiedDbNameKey(clientName[..dot], clientName[(dot + 1)..]), out table))
                return true;
            if (index.Ambiguous.Contains(clientName))
            {
                table = null;
                return false;
            }
            return index.ByBare.TryGetValue(clientName, out table);
        }

        /// <summary>
        /// Collects EAV configurations from table metadata using the collector pattern.
        /// </summary>
        internal static List<EavConfig> CollectEavConfigs(IReadOnlyCollection<IDbTable> tables)
        {
            var collector = new EavConfigCollector();
            return collector.Collect(tables);
        }

        /// <summary>
        /// Links tables using the strategy pattern for relationship detection.
        /// Orchestrates foreign key, name-based, and many-to-many detection strategies.
        /// </summary>
        private void LinkTables(IReadOnlyCollection<DbForeignKey> foreignKeys, IReadOnlyList<PrefixGroup>? prefixGroups = null)
        {
            var orchestrator = new TableRelationshipOrchestrator();
            orchestrator.LinkTables(this, foreignKeys, prefixGroups ?? Array.Empty<PrefixGroup>());
        }

        private static void ApplyAdditionalMetadata(
            List<DbTable> tables,
            IDictionary<string, IDictionary<string, object?>> additionalMetadata)
        {
            // Build a case-insensitive copy so that metadata keyed as "DBO.Users"
            // matches a table whose qualified name is "dbo.Users" (or any other
            // casing variant). Without this, misconfigured metadata is silently
            // dropped when the dictionary's default comparer is ordinal/case-sensitive.
            var ciAdditional = new Dictionary<string, IDictionary<string, object?>>(
                additionalMetadata, StringComparer.OrdinalIgnoreCase);

            foreach (var table in tables)
            {
                var qualifiedName = $"{table.TableSchema}.{table.DbName}";
                if (ciAdditional.TryGetValue(qualifiedName, out var tableExtra))
                {
                    foreach (var (key, value) in tableExtra)
                    {
                        table.Metadata[key] = value;
                    }
                }
            }
        }

        /// <summary>
        /// Detects common table name prefixes. A prefix must end with '_' and be shared by at least
        /// <paramref name="minGroupSize"/> tables to form a valid group. A prefix inside another
        /// group's (<c>wp_2_</c> in <c>wp_</c>) is a group of its own, unless it is the name of one of
        /// the tables: <c>app_user_role</c> and <c>app_user_log</c> are details of <c>app_users</c>,
        /// and belong with the other <c>app_</c> tables.
        /// </summary>
        internal static List<PrefixGroup> DetectPrefixGroups(IReadOnlyCollection<IDbTable> tables, int minGroupSize = 3)
        {
            var prefixBuckets = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var table in tables)
            {
                var name = table.DbName;
                var idx = name.IndexOf('_');
                while (idx > 0 && idx < name.Length - 1)
                {
                    var prefix = name.Substring(0, idx + 1); // includes trailing '_'
                    if (!prefixBuckets.TryGetValue(prefix, out var bucket))
                    {
                        bucket = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        prefixBuckets[prefix] = bucket;
                    }
                    bucket.Add(name);
                    idx = name.IndexOf('_', idx + 1);
                }
            }

            var entityNames = tables.Select(t => Pluralizer.Singularize(t.DbName))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool IsDetailPrefix(string prefix)
                => prefix.IndexOf('_') < prefix.Length - 1
                   && entityNames.Contains(Pluralizer.Singularize(prefix.TrimEnd('_')));

            return prefixBuckets
                .Where(kvp => kvp.Value.Count >= minGroupSize && !IsDetailPrefix(kvp.Key))
                .OrderByDescending(kvp => kvp.Value.Count)
                .ThenBy(kvp => kvp.Key.Length)
                .Select(kvp => new PrefixGroup(
                    kvp.Key,
                    kvp.Key.TrimEnd('_'),
                    kvp.Value))
                .ToList();
        }

        /// <summary>
        /// Parses manually configured prefix groups from metadata value.
        /// Format: "wp_=wp, wp2_=wp2"
        /// </summary>
        internal static List<PrefixGroup> ParsePrefixGroups(string value, IReadOnlyCollection<IDbTable> tables)
            => ParsePrefixGroups(value, tables, out _);

        /// <summary>
        /// The one reading of <c>prefix-groups</c>: model build links with the groups, and
        /// <c>ModelConfigValidator</c> reports <paramref name="problems"/> — entries that are not
        /// <c>prefix=group</c>, or whose prefix matches no table — so a typo fails model load
        /// instead of silently dropping the group.
        /// </summary>
        internal static List<PrefixGroup> ParsePrefixGroups(
            string value, IReadOnlyCollection<IDbTable> tables, out IReadOnlyList<Relationships.RelationshipMetadataProblem> problems)
        {
            var result = new List<PrefixGroup>();
            var found = new List<Relationships.RelationshipMetadataProblem>();
            problems = found;
            var entries = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var entry in entries)
            {
                var eqIdx = entry.IndexOf('=');
                var prefix = eqIdx < 0 ? "" : entry.Substring(0, eqIdx).Trim();
                var groupName = eqIdx < 0 ? "" : entry.Substring(eqIdx + 1).Trim();

                if (prefix.Length == 0 || groupName.Length == 0)
                {
                    found.Add(new Relationships.RelationshipMetadataProblem(MetadataKeys.AppSchema.PrefixGroups, entry,
                        "entries must have the form 'prefix=group'"));
                    continue;
                }

                // Ensure prefix ends with '_'
                if (!prefix.EndsWith('_'))
                    prefix += "_";

                var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var table in tables)
                {
                    if (table.DbName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        tableNames.Add(table.DbName);
                }

                if (tableNames.Count == 0)
                {
                    found.Add(new Relationships.RelationshipMetadataProblem(MetadataKeys.AppSchema.PrefixGroups, entry,
                        $"prefix '{prefix}' matches no table"));
                    continue;
                }

                result.Add(new PrefixGroup(prefix, groupName, tableNames));
            }

            return result;
        }

        public static DbModel FromTables(List<DbTable> tables, IMetadataLoader metadataLoader)
        {
            return FromTables(tables, metadataLoader, Array.Empty<DbForeignKey>());
        }

        public static DbModel FromTables(List<DbTable> tables, IMetadataLoader metadataLoader, IReadOnlyCollection<DbForeignKey> foreignKeys)
        {
            return FromTables(tables, metadataLoader, foreignKeys, null);
        }

        public static DbModel FromTables(List<DbTable> tables, IMetadataLoader metadataLoader, IReadOnlyCollection<DbForeignKey> foreignKeys, IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            return FromTables(tables, metadataLoader, foreignKeys, additionalMetadata, SignInTables.None);
        }

        internal static DbModel FromTables(List<DbTable> tables, IMetadataLoader metadataLoader, IReadOnlyCollection<DbForeignKey> foreignKeys, IDictionary<string, IDictionary<string, object?>>? additionalMetadata, SignInTables signInTables, EngineTables? engineTables = null)
        {
            foreach (var table in tables)
            {
                metadataLoader.ApplyTableMetadata(table, table.Metadata);
                foreach (var column in table.Columns)
                {
                    metadataLoader.ApplyColumnMetadata(table, column, column.Metadata);
                }
            }

            if (additionalMetadata != null)
            {
                ApplyAdditionalMetadata(tables, additionalMetadata);
            }

            // The model-wide metadata has TWO sources and the deny default must reach
            // tables from either: rule strings (":root { policy-default: deny }", the
            // documented form) arrive through ApplyDatabaseMetadata, while the hosting
            // API can pass the same key in additionalMetadata[":root"]. Build the
            // unified dictionary FIRST, then stamp from it — stamping from
            // additionalMetadata alone left every rule-string-configured model
            // fail-open, because its consumers read the table, not the model.
            var dbMetadata = new MetadataDictionary();
            metadataLoader.ApplyDatabaseMetadata(dbMetadata);

            if (additionalMetadata != null &&
                additionalMetadata.TryGetValue(":root", out var rootMetadata))
            {
                foreach (var (key, value) in rootMetadata)
                {
                    dbMetadata[key] = value;
                }
            }

            // Only 'deny' is stamped: 'allow' is the absent-policy behaviour already, so
            // stamping it would add a no-op key to every table's metadata.
            if (dbMetadata.TryGetValue(MetadataKeys.Policy.Default, out var policyDefault)
                && string.Equals(policyDefault?.ToString(), "deny", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var table in tables)
                    table.Metadata[MetadataKeys.Policy.Default] = policyDefault;
            }

            // The admin role is model-wide, but every policy seam reads a TablePolicy, so
            // the root declaration is stamped onto each table the same way. A table that
            // declares its own keeps it, and ModelConfigValidator refuses the disagreement:
            // overwriting it here would hide a per-table role the author believed in force.
            if (dbMetadata.TryGetValue(MetadataKeys.Policy.AdminRole, out var adminRole)
                && !string.IsNullOrWhiteSpace(adminRole?.ToString()))
            {
                foreach (var table in tables)
                    table.Metadata.TryAdd(MetadataKeys.Policy.AdminRole, adminRole);
            }

            // state-audit on :root is the default for every state-machine table; the table's own
            // value wins. Stamped like the admin role, because the write path reads the table.
            foreach (var key in MetadataKeys.StateMachine.AuditKeys)
                if (dbMetadata.TryGetValue(key, out var auditValue))
                    foreach (var table in tables.Where(t => t.Metadata.ContainsKey(MetadataKeys.StateMachine.StateColumn)))
                        table.Metadata.TryAdd(key, auditValue);

            // Blind-index shadow columns are server-derived search tokens: hide them
            // from every read schema surface (GraphQL types/sort/filter, LDAP, chat
            // connectors, aggregates — everything honoring Ui.Visibility). They stay
            // in the model so the encrypt transformer and the equality rewrite can
            // still target them in SQL.
            foreach (var table in tables)
            {
                var blindIndexTargets = BlindIndexColumns.TargetsOf(table.Columns);
                if (blindIndexTargets.Count == 0)
                    continue;
                foreach (var column in table.Columns)
                    if (blindIndexTargets.Contains(column.ColumnName))
                        column.Metadata[MetadataKeys.Ui.Visibility] = MetadataKeys.Ui.Hidden;
            }

            signInTables.Apply(tables, additionalMetadata);

            var schemaPrefixOptions = SchemaPrefixOptions.FromMetadata(dbMetadata);
            var prefixedTables = DeduplicateTableGraphQlNames(
                tables.Select(t => t.WithSchemaPrefix(schemaPrefixOptions)).ToList());

            // Application schema detection (WordPress, Drupal, ...) runs over EVERY table, before
            // the visible/hidden split: the detector's `visibility: hidden` must move a table out of
            // the schema, and a signature table the user hid must still count towards detection.
            // Detector metadata never overwrites a key the user set, so a user's `visibility` wins.
            AppSchema.AccountDataDefaults.Apply(prefixedTables, dbMetadata);
            var appResult = DetectAppSchema(prefixedTables, dbMetadata);

            var excludedSchemas = SchemaFieldConfig.ParseExcludedSchemas(dbMetadata);
            bool IsHiddenTable(IDbTable t) =>
                t.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden)
                || BifrostSystemTables.IsAlwaysHidden(t.DbName)
                || excludedSchemas.Contains(t.TableSchema);
            var before = new DbModel
            {
                Tables = prefixedTables.Where(t => !IsHiddenTable(t)).ToList(),
                HiddenTables = prefixedTables.Where(IsHiddenTable).ToList(),
                Metadata = dbMetadata,
            };
            var (ownEngineTables, allEngineTables) = (engineTables ?? Model.EngineTables.Of(metadataLoader))
                .Apply(prefixedTables, dbMetadata, additionalMetadata, before);

            var model =
                new DbModel()
                {
                    Tables = prefixedTables.Where(t => !IsHiddenTable(t)).ToList(),
                    HiddenTables = prefixedTables.Where(IsHiddenTable).ToList(),
                    Metadata = dbMetadata,
                    DefaultSchema = schemaPrefixOptions.DefaultSchema,
                    OwnEngineTables = ownEngineTables,
                    EngineTables = allEngineTables,
                };

            // Detect or parse prefix groups for name-based linking, over the hidden tables too: a
            // name must not reach another group's table because its own group's is hidden.
            List<PrefixGroup> prefixGroups;
            if (dbMetadata.TryGetValue(MetadataKeys.AppSchema.PrefixGroups, out var pgValue) &&
                pgValue?.ToString() is { Length: > 0 } pgStr)
            {
                prefixGroups = ParsePrefixGroups(pgStr, prefixedTables);
            }
            else
            {
                prefixGroups = DetectPrefixGroups(prefixedTables);
            }

            // Fold the detected application schema's prefix groups and synthetic foreign keys
            // into the link inputs.
            IReadOnlyCollection<DbForeignKey> allForeignKeys = foreignKeys;
            if (appResult != null)
            {
                prefixGroups = MergePrefixGroups(prefixGroups, appResult);
                var syntheticFks = BuildSyntheticForeignKeys(appResult, model);
                if (syntheticFks.Count > 0)
                    allForeignKeys = foreignKeys.Concat(syntheticFks).ToList();
            }

            model.EavConfigs = CollectEavConfigs(model.Tables);

            model.ForeignKeys = allForeignKeys;
            model.LinkTables(allForeignKeys, prefixGroups);
            UnlinkHistoryTargets(model);
            return model;
        }

        /// <summary>
        /// Removes every relationship link that touches a resolved history target.
        /// History targets are system tables (epic decision D2): trail data is
        /// reachable ONLY through the generated <c>&lt;table&gt;History</c> fields,
        /// which force the entity discriminator, tenant scope, and crypto image
        /// projection — so no navigable link (schema join field, filter
        /// relationship, nested sync collection, aggregate hop) may reach a target.
        /// Stripping the links here, at the single place links are built, means
        /// schema emission, resolver wiring, and query construction all simply
        /// never see them instead of each re-implementing the exclusion. The
        /// tables themselves stay in the model: the change-history writer and the
        /// trail read field still resolve them by name.
        /// </summary>
        private static void UnlinkHistoryTargets(DbModel model)
        {
            var targets = Core.Schema.HistorySurface.ResolveTargets(model);
            if (targets.Count == 0)
                return;

            foreach (var table in model.Tables)
            {
                if (targets.Contains(table))
                {
                    table.SingleLinks.Clear();
                    table.MultiLinks.Clear();
                    table.ManyToManyLinks.Clear();
                    continue;
                }

                // The table's own foreign keys to a target stay for the write check.
                if (table is DbTable writable)
                    foreach (var link in table.SingleLinks.Values.Where(link => targets.Contains(link.ParentTable)))
                        writable.WriteOnlyLinks.Add(link);
                RemoveWhere(table.SingleLinks, link => targets.Contains(link.ParentTable) || targets.Contains(link.ChildTable));
                RemoveWhere(table.MultiLinks, link => targets.Contains(link.ParentTable) || targets.Contains(link.ChildTable));

                foreach (var key in table.ManyToManyLinks
                             .Where(kv => targets.Contains(kv.Value.SourceTable)
                                          || targets.Contains(kv.Value.JunctionTable)
                                          || targets.Contains(kv.Value.TargetTable))
                             .Select(kv => kv.Key).ToList())
                {
                    table.ManyToManyLinks.Remove(key);
                }
            }
        }

        private static void RemoveWhere(IDictionary<string, TableLinkDto> links, Func<TableLinkDto, bool> predicate)
        {
            foreach (var key in links.Where(kv => predicate(kv.Value)).Select(kv => kv.Key).ToList())
                links.Remove(key);
        }

        /// <summary>
        /// Runs application-schema detection (WordPress, Drupal, ...) over every table, hidden or
        /// not, and applies the detected schema's table and column metadata. A key the user's
        /// metadata already set on a table or column is kept: detector metadata is only a default.
        /// Returns null when nothing is detected.
        /// </summary>
        private static AppSchema.AppSchemaResult? DetectAppSchema(
            List<DbTable> tables,
            IDictionary<string, object?> dbMetadata)
        {
            var existingSchemas = tables.Select(t => t.TableSchema).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var appResult = AppSchema.AppSchemaDetectionService.Default.Detect(
                tables.Cast<IDbTable>().ToList(), dbMetadata, existingSchemas);
            if (appResult == null)
                return null;

            var tableMetadata = new Dictionary<string, IDictionary<string, object?>>(
                appResult.AdditionalMetadata, StringComparer.OrdinalIgnoreCase);
            var columnMetadata = new Dictionary<string, IDictionary<string, object?>>(
                appResult.ColumnMetadata, StringComparer.OrdinalIgnoreCase);
            foreach (var table in tables)
            {
                var qualifiedName = $"{table.TableSchema}.{table.DbName}";
                if (tableMetadata.TryGetValue(qualifiedName, out var tableExtra))
                    foreach (var (key, value) in tableExtra)
                        table.Metadata.TryAdd(key, value);

                if (columnMetadata.Count == 0)
                    continue;
                foreach (var column in table.Columns)
                {
                    if (columnMetadata.TryGetValue($"{qualifiedName}.{column.ColumnName}", out var columnExtra)
                        || columnMetadata.TryGetValue($"{table.DbName}.{column.ColumnName}", out columnExtra))
                        foreach (var (key, value) in columnExtra)
                            column.Metadata.TryAdd(key, value);
                }
            }
            return appResult;
        }

        /// <summary>
        /// Merges detector-supplied prefix groups with the manually-configured/detected
        /// ones. Manual groups always win — they were parsed/detected first — so a
        /// detected group is appended only when its prefix is not already present.
        /// </summary>
        private static List<PrefixGroup> MergePrefixGroups(List<PrefixGroup> manual, AppSchema.AppSchemaResult appResult)
        {
            var merged = new List<PrefixGroup>(manual);
            foreach (var pg in appResult.PrefixGroups)
            {
                if (!merged.Any(g => string.Equals(g.Prefix, pg.Prefix, StringComparison.OrdinalIgnoreCase)))
                    merged.Add(pg);
            }
            return merged;
        }

        /// <summary>
        /// Converts a detector's synthetic foreign keys into <see cref="DbForeignKey"/>
        /// objects. A synthetic FK names its tables by bare DbName and carries no schema,
        /// while one database may hold the same application in several schemas (two
        /// WordPress sites, each with its own <c>wp_posts</c>). So every table whose DbName
        /// is the child end gets the FK, with the parent resolved in THAT table's schema:
        /// the link never crosses schemas, and a child whose schema lacks the parent gets
        /// none.
        /// </summary>
        internal static List<DbForeignKey> BuildSyntheticForeignKeys(AppSchema.AppSchemaResult appResult, IDbModel model)
        {
            var syntheticFks = new List<DbForeignKey>();
            if (appResult.ExplicitForeignKeys.Count == 0)
                return syntheticFks;

            foreach (var sfk in appResult.ExplicitForeignKeys)
            foreach (var childTable in model.Tables)
            {
                if (!string.Equals(childTable.DbName, sfk.ChildTable, StringComparison.OrdinalIgnoreCase)
                    || !model.TryGetTableFromDbName(childTable.TableSchema, sfk.ParentTable, out var parentTable))
                    continue;

                syntheticFks.Add(new DbForeignKey
                {
                    ConstraintName = $"SFK_{sfk.ChildTable}_{sfk.ChildColumn}_{sfk.ParentTable}_{sfk.ParentColumn}",
                    ChildTableSchema = childTable.TableSchema,
                    ChildTableName = childTable.DbName,
                    ChildColumnNames = new[] { sfk.ChildColumn },
                    ParentTableSchema = parentTable.TableSchema,
                    ParentTableName = parentTable.DbName,
                    ParentColumnNames = new[] { sfk.ParentColumn },
                });
            }
            return syntheticFks;
        }

        /// <summary>
        /// Ensures every table has a unique GraphQlName. Schema prefixing is optional
        /// and disabled by default, so two tables in different schemas can still share
        /// a name (e.g. Apache AGE creates an _ag_label_edge table in every graph
        /// schema). Identical names would produce duplicate GraphQL types and crash the
        /// schema build, so collisions are disambiguated with the schema prefix here —
        /// mirroring <see cref="ColumnDto.DeduplicateGraphQlNames"/> for columns. The
        /// first occurrence keeps its bare name for backward compatibility.
        /// </summary>
        private static List<DbTable> DeduplicateTableGraphQlNames(List<DbTable> tables)
        {
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<DbTable>(tables.Count);
            foreach (var table in tables)
            {
                if (taken.Add(table.GraphQlName))
                {
                    result.Add(table);
                    continue;
                }

                var baseName = $"{table.TableSchema.ToGraphQl()}_{table.GraphQlName}";
                var candidate = baseName;
                var suffix = 2;
                while (!taken.Add(candidate))
                    candidate = $"{baseName}_{suffix++}";

                result.Add(table.WithGraphQlName(candidate));
            }
            return result;
        }
    }

    public record PrefixGroup(string Prefix, string GroupName, HashSet<string> TableDbNames);

    public enum MutateActions
    {
        Insert,
        Update,
        Delete,
        Upsert
    }

    public interface IDbSchema
    {
        public string DbName { get; }
        public string GraphQlName { get; }
    }

    public interface ISchemaNames : IDbSchema
    {
        public string NormalizedName { get; }
    }
    public interface IDbTable
    {
        /// <summary>
        /// The name of the table as it is in the database, includes spaces and special characters
        /// </summary>
        string DbName { get; init; }

        /// <summary>
        /// The name translated so that it can be used as a graphql identifier
        /// </summary>
        string GraphQlName { get; init; }

        /// <summary>
        /// The table name translated so that it can be used to predict matches from other tables and columns
        /// </summary>
        string NormalizedName { get; }

        /// <summary>
        /// The schema that the table belongs to using its database name
        /// </summary>
        string TableSchema { get; init; }

        /// <summary>
        /// The graphql name of the table, including the schema if it is not dbo
        /// </summary>
        string ColumnEnumTypeName { get; }
        string ColumnFilterTypeName { get; }
        string TableFilterTypeName { get; }
        string TableColumnSortEnumName { get; }
        string AggregateValueTypeName { get; }

        string GetActionTypeName(MutateActions action);

        IEnumerable<ColumnDto> Columns { get; }
        IDictionary<string, ColumnDto> ColumnLookup { get; init; }
        IDictionary<string, ColumnDto> GraphQlLookup { get; init; }
        IDictionary<string, TableLinkDto> SingleLinks { get; init; }
        IDictionary<string, TableLinkDto> MultiLinks { get; init; }
        IDictionary<string, ManyToManyLink> ManyToManyLinks { get; init; }
        IEnumerable<ColumnDto> KeyColumns { get; }

        /// <summary>
        /// Indexes on this table (key columns in key order), read from the
        /// database catalog. Empty when the provider supplies no index data.
        /// </summary>
        IReadOnlyList<DbIndex> Indexes { get; }

        /// <summary>
        /// The writes the connected database login holds grants for on this table, read once
        /// at model load (<see cref="ITableGrantReader"/>); null when unknown. Presentation
        /// only: <c>_dbSchema.allowedActions</c> drops an action the login lacks, and the
        /// database still refuses the write itself.
        /// </summary>
        TableWriteGrants? LoginGrants => null;

        string DbTableRef { get; }

        bool MatchName(string fullName);

        IDictionary<string, object?> Metadata { get; init; }
        string? GetMetadataValue(string property);
        bool CompareMetadata(string property, string value);
    }


    public class TableLinkDto
    {
        public TableLinkDto() { }
        /// <summary>The name of the join in the scope of the table being linked from, it is context dependent. The ParentTable and ChildTable properties refer to the same tables from both sides of the link.</summary>
        public string Name { get; init; } = null!;
        /// <summary>
        /// The relationship discovery strategy that produced this link. This is
        /// exposed by <c>_dbSchema</c> so presentation clients can distinguish
        /// a database foreign key from a convention-based relationship without
        /// inferring it from names.
        /// </summary>
        public TableLinkRelationshipKind RelationshipKind { get; init; } = TableLinkRelationshipKind.ForeignKey;
        /// <summary>
        /// The foreign-key constraint's name, for a <see cref="TableLinkRelationshipKind.ForeignKey"/>
        /// link read from the schema; empty or null for other links. <c>constraint-messages</c>
        /// uses it to tell a key's two tables from another table's key of the same name.
        /// </summary>
        public string? ConstraintName { get; init; }
        /// <summary>
        /// The foreign key's ON DELETE rule (<see cref="DbForeignKey.OnDelete"/>) for a
        /// <see cref="TableLinkRelationshipKind.ForeignKey"/> link read from the schema; null for
        /// other links and when the reader could not tell.
        /// </summary>
        public string? OnDelete { get; init; }
        /// <summary>Parent table always refers to the one in one to many relations in database joins</summary>
        public IDbTable ParentTable { get; init; } = null!;
        /// <summary>Child table always refers to the many in one to many relations in database joins</summary>
        public IDbTable ChildTable { get; init; } = null!;
        /// <summary>Parent id always refers to the one in one to many relations in database joins. For composite-key FKs this is the first column; the full ordered list is on <see cref="ParentIds"/>.</summary>
        public ColumnDto ParentId { get; init; } = null!;
        /// <summary>Child id always refers to the many in one to many relations in database joins. For composite-key FKs this is the first column; the full ordered list is on <see cref="ChildIds"/>.</summary>
        public ColumnDto ChildId { get; init; } = null!;
        /// <summary>
        /// Full ordered list of parent-side columns for the link. Single-column
        /// FKs populate exactly one entry that matches <see cref="ParentId"/>.
        /// Defaults to a singleton over <see cref="ParentId"/> when callers
        /// only set the single-column properties (back-compat).
        /// </summary>
        public IReadOnlyList<ColumnDto> ParentIds
        {
            get => _parentIds ?? (ParentId is null ? Array.Empty<ColumnDto>() : new[] { ParentId });
            init => _parentIds = value;
        }
        private readonly IReadOnlyList<ColumnDto>? _parentIds;
        /// <summary>
        /// Full ordered list of child-side columns for the link. Single-column
        /// FKs populate exactly one entry that matches <see cref="ChildId"/>.
        /// </summary>
        public IReadOnlyList<ColumnDto> ChildIds
        {
            get => _childIds ?? (ChildId is null ? Array.Empty<ColumnDto>() : new[] { ChildId });
            init => _childIds = value;
        }
        private readonly IReadOnlyList<ColumnDto>? _childIds;
        /// <summary>True when the FK spans more than one column pair.</summary>
        public bool IsComposite => ChildIds.Count > 1;
        /// <summary>Optional GraphQL field override used when navigating from parent to child.</summary>
        public string? ChildFieldNameOverride { get; init; }
        /// <summary>
        /// Optional GraphQL field override used when navigating from child to parent.
        /// Set when a table references the same parent through more than one foreign
        /// key (orders -> addresses for both billing and shipping): the parent's own
        /// name can only describe one of them, so each link is named for its FK role
        /// instead. Null for the ordinary single-FK case, which keeps the parent name.
        /// </summary>
        public string? ParentFieldNameOverride { get; init; }
        /// <summary>
        /// When set, this link is polymorphic: the child join is additionally
        /// constrained by a constant equality (e.g. <c>notes.entity_type = 'company'</c>)
        /// so a single shared child table surfaces as a distinct navigable
        /// collection on each referenced parent. Null for ordinary links.
        /// </summary>
        public LinkConstantPredicate? TypePredicate { get; init; }
        /// <summary>The GraphQL field name used when navigating from child to parent.</summary>
        public string ParentFieldName => ParentFieldNameOverride ?? ParentTable.GraphQlName;
        /// <summary>The GraphQL field name used when navigating from parent to child.</summary>
        public string ChildFieldName => ChildFieldNameOverride
            ?? (string.Equals(ParentTable.GraphQlName, ChildTable.GraphQlName, StringComparison.OrdinalIgnoreCase)
            ? $"{ChildTable.GraphQlName}_children"
            : ChildTable.GraphQlName);

        // SQL-fragment builders for this link now live in QueryModel.TableLinkSql so
        // the Model layer stays pure data (no dialect, no SQL text). See that class
        // and its sole consumer GqlAggregateColumn.
        public override string ToString() => $"{Name}-[{ChildId.TableName}.{ChildId.ColumnName}={ParentId.TableName}.{ParentId.ColumnName}]";
    }

    /// <summary>
    /// Provenance of a relationship discovered for a <see cref="TableLinkDto"/>.
    /// This is deliberately distinct from app-metadata presentation relationship
    /// kinds: it describes how a database-model link was discovered.
    /// </summary>
    public enum TableLinkRelationshipKind
    {
        ForeignKey,
        NameBased,
        Polymorphic,
    }

    /// <summary>
    /// A constant equality predicate applied to a polymorphic child join —
    /// the discriminator <paramref name="Column"/> on the child table must
    /// equal <paramref name="Value"/> (e.g. <c>entity_type = "company"</c>).
    /// </summary>
    public sealed record LinkConstantPredicate(ColumnDto Column, object Value);

    /// <summary>
    /// Represents a many-to-many relationship between two tables through a junction table.
    /// The junction table is hidden from the GraphQL schema; queries through this link
    /// automatically join through the junction table.
    /// </summary>
    public sealed class ManyToManyLink
    {
        /// <summary>The GraphQL field name for this link on the source table.</summary>
        public string Name { get; init; } = null!;

        /// <summary>The source table (the table that exposes this M:N field).</summary>
        public IDbTable SourceTable { get; init; } = null!;

        /// <summary>The junction/bridge table that connects source and target.</summary>
        public IDbTable JunctionTable { get; init; } = null!;

        /// <summary>The target table (the table returned by the M:N field).</summary>
        public IDbTable TargetTable { get; init; } = null!;

        /// <summary>The column on the source table that joins to the junction table (typically the PK).</summary>
        public ColumnDto SourceColumn { get; init; } = null!;

        /// <summary>The column on the junction table that references the source table.</summary>
        public ColumnDto JunctionSourceColumn { get; init; } = null!;

        /// <summary>The column on the junction table that references the target table.</summary>
        public ColumnDto JunctionTargetColumn { get; init; } = null!;

        /// <summary>The column on the target table that the junction references (typically the PK).</summary>
        public ColumnDto TargetColumn { get; init; } = null!;

        /// <summary>
        /// True when the junction table carries extra (non-key, non-FK) data columns
        /// beyond the two foreign keys — e.g. an enrollment date or a sort order. The
        /// link is still a many-to-many bridge; this flag lets a client reveal those
        /// payload columns instead of hiding the junction entirely.
        /// </summary>
        public bool HasPayload { get; init; }

        /// <summary>
        /// True when either leg of the bridge rests on a COMPOSITE foreign key, so the
        /// single <see cref="SourceColumn"/>/<see cref="JunctionSourceColumn"/> (and target)
        /// pairs recorded here describe only the FIRST column of that key.
        ///
        /// <para>This type cannot represent a multi-column leg, and the columns above are
        /// what every consumer joins on — so on a composite bridge the join is broader than
        /// the relationship: it matches every row agreeing on the first column while ignoring
        /// the rest of the key (a tenant discriminator, typically). Auto-detection never
        /// produces such a link (it filters composite FKs out), and model load refuses a
        /// <c>many-to-many:</c> metadata declaration that does. The flag is what that refusal, the
        /// LDAP group-membership check and the query-time guard read, so no path ever joins on a
        /// partial key.</para>
        /// </summary>
        public bool IsComposite { get; init; }

        public override string ToString() =>
            $"M:N[{SourceTable.DbName}.{SourceColumn.ColumnName} -> {JunctionTable.DbName}({JunctionSourceColumn.ColumnName},{JunctionTargetColumn.ColumnName}) -> {TargetTable.DbName}.{TargetColumn.ColumnName}]";
    }

    public record SchemaRef(string Catalog, string Schema);
    public record TableRef(string Catalog, string Schema, string Table)
        : SchemaRef(Catalog, Schema);
    public record ColumnRef(string Catalog, string Schema, string Table, string Column)
        : TableRef(Catalog, Schema, Table);


}
