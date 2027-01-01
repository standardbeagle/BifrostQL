using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BifrostQL.Core.Model
{
    public sealed class DbTable : ISchemaNames, IDbTable
    {
        /// <summary>
        /// The name of the table as it is in the database, includes spaces and special characters
        /// </summary>
        public string DbName { get; init; } = null!;
        /// <summary>
        /// The name translated so that it can be used as a graphql identifier
        /// </summary>
        public string GraphQlName { get; init; } = null!;
        /// <summary>
        /// The table name translated so that it can be used to predict matches from other tables and columns
        /// </summary>
        public string NormalizedName { get; init; } = null!;
        /// <summary>
        /// The schema that the table belongs to using its database name
        /// </summary>
        public string TableSchema { get; init; } = null!;
        public string TableType { get; init; } = null!;
        private MetadataDictionary _metadata = new();
        public IDictionary<string, object?> Metadata { get => _metadata; init => _metadata = MetadataDictionary.ShareOrCopy(value); }
        public string? GetMetadataValue(string property) => Metadata.TryGetValue(property, out var v) ? v?.ToString() : null;
        public bool GetMetadataBool(string property, bool defaultValue) => Utils.MetadataSwitch.Parse(GetMetadataValue(property), defaultValue);
        public bool CompareMetadata(string property, string value)
        {
            if (!Metadata.TryGetValue(property, out var v)) return false;
            return string.Equals(v?.ToString(), value, StringComparison.InvariantCultureIgnoreCase);
        }

        /// <summary>
        /// The graphql name of the table, prefixed with its schema unless that is
        /// <see cref="SchemaPrefixOptions"/>' default schema. Model-free, so it cannot see the
        /// model's configured default schema or other tables' names: resolve a client-supplied
        /// name through <see cref="IDbModel.TryGetTableByFullGraphQlName"/>, whose index applies
        /// both.
        /// </summary>
        public string FullName =>
            SchemaQualifiedGraphQlName(TableSchema, GraphQlName, SchemaPrefixOptions.Disabled.DefaultSchema) ?? GraphQlName;

        /// <summary>
        /// The schema-qualified GraphQL alias <c>{schema}_{graphQlName}</c>, or null for a table
        /// in <paramref name="defaultSchema"/>, whose alias would be its bare name.
        /// </summary>
        internal static string? SchemaQualifiedGraphQlName(string tableSchema, string graphQlName, string defaultSchema) =>
            string.Equals(tableSchema, defaultSchema, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"{tableSchema}_{graphQlName}";

        public string ColumnEnumTypeName => $"{GraphQlName}Enum";
        public string ColumnFilterTypeName => $"FilterType{GraphQlName}EnumInput";
        public string TableFilterTypeName => $"TableFilter{GraphQlName}Input";
        public string TableColumnSortEnumName => $"{GraphQlName}SortEnum";
        public string AggregateValueTypeName => $"{GraphQlName}_AggregateValue";
        public bool MatchName(string fullName) =>
            string.Equals(FullName, fullName, StringComparison.InvariantCultureIgnoreCase)
            || string.Equals(GraphQlName, fullName, StringComparison.InvariantCultureIgnoreCase);
        public string GetActionTypeName(MutateActions action) => $"{action}_{GraphQlName}";

        public IEnumerable<ColumnDto> Columns => ColumnLookup.Values;
        public IDictionary<string, ColumnDto> ColumnLookup { get; init; } = null!;
        public IDictionary<string, ColumnDto> GraphQlLookup { get; init; } = null!;
        public IDictionary<string, TableLinkDto> SingleLinks { get; init; } = new Dictionary<string, TableLinkDto>(StringComparer.InvariantCultureIgnoreCase);
        public IDictionary<string, TableLinkDto> MultiLinks { get; init; } = new Dictionary<string, TableLinkDto>(StringComparer.InvariantCultureIgnoreCase);
        public IDictionary<string, ManyToManyLink> ManyToManyLinks { get; init; } = new Dictionary<string, ManyToManyLink>(StringComparer.InvariantCultureIgnoreCase);
        /// <summary>
        /// This table's foreign keys no field, filter or join follows, so they are not in
        /// <see cref="SingleLinks"/>: the parent is a hidden table or a history table. A write still
        /// references the parent row, so the write check reads them
        /// (<see cref="Modules.TenantForeignKeyMutationTransformer"/>).
        /// </summary>
        internal IList<TableLinkDto> WriteOnlyLinks { get; init; } = new List<TableLinkDto>();
        /// <summary>
        /// The foreign keys through which the database removes rows with a deleted row of this table
        /// (<c>ON DELETE CASCADE</c>), this table being the parent. Also those of hidden tables, which
        /// <see cref="MultiLinks"/> does not hold.
        /// </summary>
        internal IList<TableLinkDto> DeleteCascades { get; init; } = new List<TableLinkDto>();
        private ColumnDto[]? _keyColumns;
        // Materialized once: the column set is fixed after model build (ColumnLookup is
        // only read post-construction), and hot per-request paths (RESP key parsing,
        // pgwire, blob addressing) re-enumerate this on every command.
        public IEnumerable<ColumnDto> KeyColumns => _keyColumns ??= Columns.Where(c => c.IsPrimaryKey).ToArray();

        /// <summary>
        /// Indexes on this table, attached at model build from the schema read.
        /// Mutable (not init-only) because the loader clones tables first and
        /// attaches the read's indexes to the clones afterwards.
        /// </summary>
        public IReadOnlyList<DbIndex> Indexes { get; set; } = Array.Empty<DbIndex>();

        /// <summary>
        /// The connected login's write grants on this table, attached at model build from the
        /// schema read (<see cref="SchemaData.TableGrants"/>); null when unknown. Mutable for
        /// the same reason as <see cref="Indexes"/>.
        /// </summary>
        public TableWriteGrants? LoginGrants { get; set; }

        /// <summary>
        /// The columns a foreign key of another row, in any table, follows when they are updated
        /// (<c>ON UPDATE CASCADE</c>, <c>SET NULL</c> or <c>SET DEFAULT</c>). Read on PostgreSQL only,
        /// from every key the catalog holds, also one no link was made for.
        /// </summary>
        public IReadOnlyCollection<string> FollowedOnUpdate { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Whether the table is a partition, has partitions, or inherits from or is inherited by another
        /// table, so its rows can also be read and written through that table. Read on PostgreSQL only.
        /// </summary>
        public bool SharesRowsWithRelatives { get; set; }

        /// <summary>
        /// Whether a row written to <paramref name="left"/> may be read from <paramref name="right"/>:
        /// the same table, or two that each share rows with relatives, whose relation is not asked.
        /// </summary>
        internal static bool MayHoldTheSameRows(IDbTable left, IDbTable right)
            => (string.Equals(left.DbName, right.DbName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(left.TableSchema, right.TableSchema, StringComparison.OrdinalIgnoreCase))
                || (left is DbTable { SharesRowsWithRelatives: true } && right is DbTable { SharesRowsWithRelatives: true });

        public string DbTableRef => string.IsNullOrWhiteSpace(TableSchema) ? $"[{DbName}]" : $"[{TableSchema}].[{DbName}]";

        /// <summary>
        /// Detected column prefix groups for this table.
        /// Populated during model building when prefix-aware column matching is enabled.
        /// </summary>
        public IReadOnlyList<ColumnPrefixGroup> ColumnPrefixGroups { get; init; } = Array.Empty<ColumnPrefixGroup>();

        /// <summary>
        /// Gets columns grouped by their detected prefixes.
        /// </summary>
        public Dictionary<string, List<ColumnDto>> GetColumnsByPrefix()
        {
            var result = new Dictionary<string, List<ColumnDto>>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in ColumnPrefixGroups)
            {
                result[group.Prefix] = group.Columns.ToList();
            }
            return result;
        }

        /// <summary>
        /// Checks if this table has columns with the specified prefix.
        /// </summary>
        public bool HasColumnPrefix(string prefix)
        {
            return ColumnPrefixGroups.Any(g => 
                string.Equals(g.Prefix, prefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g.GroupName, prefix, StringComparison.OrdinalIgnoreCase));
        }

        public override string ToString()
        {
            return $"[{TableSchema}].[{DbName}]";
        }

        public static DbTable FromReader(IDataReader reader, IReadOnlyCollection<ColumnDto>? columns = null)
        {
            var name = (string)reader["TABLE_NAME"];
            var graphQlName = name.ToGraphQl("tbl");
            var columnList = columns ?? Array.Empty<ColumnDto>();
            
            // Build GraphQlLookup using the already-computed GraphQlName on each column
            // (which has been deduplicated by ColumnDto.DeduplicateGraphQlNames)
            var graphQlLookup = new Dictionary<string, ColumnDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var col in columnList)
            {
                if (!graphQlLookup.ContainsKey(col.GraphQlName))
                {
                    graphQlLookup[col.GraphQlName] = col;
                }
            }
            
            return new DbTable
            {
                DbName = name,
                GraphQlName = graphQlName,
                NormalizedName = DbModel.Pluralizer.Singularize(name),
                TableSchema = (string)reader["TABLE_SCHEMA"],
                TableType = (string)reader["TABLE_TYPE"],
                ColumnLookup = columnList.ToDictionary(c => c.ColumnName, StringComparer.OrdinalIgnoreCase),
                GraphQlLookup = graphQlLookup,
            };
        }

        /// <summary>
        /// Returns a new DbTable with the GraphQlName prefixed according to the schema prefix options.
        /// All other properties including column lookups, links, and metadata are shared with the original.
        /// </summary>
        internal DbTable WithSchemaPrefix(SchemaPrefixOptions options)
        {
            var prefixedName = options.ApplyPrefix(GraphQlName, TableSchema);
            if (string.Equals(prefixedName, GraphQlName, StringComparison.Ordinal))
                return this;

            return new DbTable
            {
                DbName = DbName,
                GraphQlName = prefixedName,
                NormalizedName = NormalizedName,
                TableSchema = TableSchema,
                TableType = TableType,
                Metadata = Metadata,
                ColumnLookup = ColumnLookup,
                GraphQlLookup = GraphQlLookup,
                SingleLinks = SingleLinks,
                MultiLinks = MultiLinks,
                ManyToManyLinks = ManyToManyLinks,
                WriteOnlyLinks = WriteOnlyLinks,
                DeleteCascades = DeleteCascades,
                ColumnPrefixGroups = ColumnPrefixGroups,
                Indexes = Indexes,
                LoginGrants = LoginGrants,
                FollowedOnUpdate = FollowedOnUpdate,
                SharesRowsWithRelatives = SharesRowsWithRelatives,
            };
        }

        /// <summary>
        /// Returns a new DbTable with a modified GraphQlName.
        /// Used for deduplicating GraphQL names when multiple tables have the same name.
        /// </summary>
        internal DbTable WithGraphQlName(string newGraphQlName)
        {
            return new DbTable
            {
                DbName = DbName,
                GraphQlName = newGraphQlName,
                NormalizedName = NormalizedName,
                TableSchema = TableSchema,
                TableType = TableType,
                Metadata = Metadata,
                ColumnLookup = ColumnLookup,
                GraphQlLookup = GraphQlLookup,
                SingleLinks = SingleLinks,
                MultiLinks = MultiLinks,
                ManyToManyLinks = ManyToManyLinks,
                WriteOnlyLinks = WriteOnlyLinks,
                DeleteCascades = DeleteCascades,
                ColumnPrefixGroups = ColumnPrefixGroups,
                Indexes = Indexes,
                LoginGrants = LoginGrants,
                FollowedOnUpdate = FollowedOnUpdate,
                SharesRowsWithRelatives = SharesRowsWithRelatives,
            };
        }

        /// <summary>
        /// Returns a new DbTable with detected column prefix groups.
        /// </summary>
        internal DbTable WithColumnPrefixGroups(IReadOnlyList<ColumnPrefixGroup> prefixGroups)
        {
            return new DbTable
            {
                DbName = DbName,
                GraphQlName = GraphQlName,
                NormalizedName = NormalizedName,
                TableSchema = TableSchema,
                TableType = TableType,
                Metadata = Metadata,
                ColumnLookup = ColumnLookup,
                GraphQlLookup = GraphQlLookup,
                SingleLinks = SingleLinks,
                MultiLinks = MultiLinks,
                ManyToManyLinks = ManyToManyLinks,
                WriteOnlyLinks = WriteOnlyLinks,
                DeleteCascades = DeleteCascades,
                ColumnPrefixGroups = prefixGroups,
                Indexes = Indexes,
                LoginGrants = LoginGrants,
                FollowedOnUpdate = FollowedOnUpdate,
                SharesRowsWithRelatives = SharesRowsWithRelatives,
            };
        }
    }
}
