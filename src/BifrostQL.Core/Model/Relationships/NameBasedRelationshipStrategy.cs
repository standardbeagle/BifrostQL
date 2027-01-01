using Pluralize.NET.Core;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Model.Relationships
{
    /// <summary>
    /// Discovers table relationships by analyzing column names and matching them to table names.
    /// Handles prefix-aware matching (e.g., wp_users table with user_id column from wp_posts).
    /// </summary>
    public sealed class NameBasedRelationshipStrategy : ITableRelationshipStrategy
    {
        private sealed class SchemaTableColumnComparer : IEqualityComparer<(string TableSchema, string TableName, string ColumnName)>
        {
            public bool Equals((string TableSchema, string TableName, string ColumnName) x, 
                               (string TableSchema, string TableName, string ColumnName) y)
                => StringComparer.OrdinalIgnoreCase.Equals(x.TableSchema, y.TableSchema) &&
                   StringComparer.OrdinalIgnoreCase.Equals(x.TableName, y.TableName) &&
                   StringComparer.OrdinalIgnoreCase.Equals(x.ColumnName, y.ColumnName);

            public int GetHashCode((string TableSchema, string TableName, string ColumnName) obj)
                => StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TableSchema) ^
                   StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TableName) ^
                   StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ColumnName);
        }
        private readonly IReadOnlyList<PrefixGroup> _prefixGroups;

        /// <summary>
        /// Candidate parent tables by match name (NormalizedName, or the prefix-stripped
        /// singular for a prefix group), schema-aware. A table's bare name is not its
        /// identity: <c>hr.employee</c> and <c>payroll.employee</c> share one. A column
        /// resolves to the same-named table in its own table's schema; failing that, to
        /// the one schema that defines the name. A name defined in two or more other
        /// schemas is not inferred — picking one would link across schemas by read order.
        /// </summary>
        private sealed class SingleKeyTableIndex
        {
            private readonly Dictionary<(string Schema, string Name), IDbTable> _bySchema = new(new SchemaTableComparer());
            private readonly Dictionary<string, List<IDbTable>> _byName = new(StringComparer.InvariantCultureIgnoreCase);

            public SingleKeyTableIndex(IEnumerable<(IDbTable Table, string MatchName)> candidates)
            {
                foreach (var (table, matchName) in candidates)
                {
                    // First-wins within one schema (two tables singularizing to the
                    // same name), as before.
                    if (!_bySchema.TryAdd((table.TableSchema, matchName), table))
                        continue;
                    if (!_byName.TryGetValue(matchName, out var list))
                    {
                        list = new List<IDbTable>();
                        _byName[matchName] = list;
                    }
                    list.Add(table);
                }
            }

            public IDbTable? Find(string schema, string normalizedName)
            {
                if (_bySchema.TryGetValue((schema, normalizedName), out var sameSchema))
                    return sameSchema;
                return _byName.TryGetValue(normalizedName, out var candidates) && candidates.Count == 1
                    ? candidates[0]
                    : null;
            }
        }

        public NameBasedRelationshipStrategy(IReadOnlyList<PrefixGroup>? prefixGroups = null)
        {
            // Longest first: wp_2_posts is in the wp_2_ group before it is in the wp_ group.
            _prefixGroups = (prefixGroups ?? Array.Empty<PrefixGroup>())
                .OrderByDescending(g => g.Prefix.Length)
                .ToList();
        }

        /// <inheritdoc />
        public void DiscoverRelationships(IDbModel model, IReadOnlyCollection<DbForeignKey> foreignKeys)
        {
            // Get columns already linked by foreign keys to avoid duplicates
            var fkLinkedColumns = GetFkLinkedColumns(model, foreignKeys);

            // Non-prefixed candidate parents, filtered to tables with exactly ONE
            // primary key column so that all downstream KeyColumns.First() calls (in
            // DiscoverRelationships and FindIdMatches) are safe — this is the single
            // guard for those three call-sites, matching the repo pattern of guarding
            // at candidate-selection time rather than scattering checks through the code.
            var singleTables = new SingleKeyTableIndex(model.Tables
                .Where(t => t.KeyColumns.Count() == 1)
                .Select(t => (t, t.NormalizedName)));

            // Per-prefix-group lookup, longest prefix first
            var prefixLookups = BuildPrefixLookups(model);

            // Find column-to-table matches
            var idMatches = FindIdMatches(model, singleTables, prefixLookups, fkLinkedColumns);

            // Create links for matches
            foreach (var idMatch in idMatches)
            {
                // A child already linked to this parent (by a foreign key or an earlier name
                // match) keeps that link; a name match never adds a second one.
                if (idMatch.table.SingleLinks.Values.Any(l => ReferenceEquals(l.ParentTable, idMatch.parent)))
                    continue;

                var parentFieldName = LinkFieldNames.Unique(idMatch.table, idMatch.parent.GraphQlName);
                idMatch.table.SingleLinks.Add(parentFieldName,
                    new TableLinkDto
                    {
                        Name = idMatch.parent.GraphQlName,
                        RelationshipKind = TableLinkRelationshipKind.NameBased,
                        ParentFieldNameOverride =
                            string.Equals(parentFieldName, idMatch.parent.GraphQlName, StringComparison.Ordinal)
                                ? null
                                : parentFieldName,
                        ChildId = idMatch.column,
                        ParentId = idMatch.parent.KeyColumns.First(),
                        ChildTable = idMatch.table,
                        ParentTable = idMatch.parent
                    });

                var childFieldName = LinkFieldNames.ChildCollection(idMatch.parent, idMatch.table);
                idMatch.parent.MultiLinks.Add(childFieldName,
                    new TableLinkDto
                    {
                        Name = idMatch.table.GraphQlName,
                        RelationshipKind = TableLinkRelationshipKind.NameBased,
                        ChildFieldNameOverride = childFieldName,
                        ChildId = idMatch.column,
                        ParentId = idMatch.parent.KeyColumns.First(),
                        ChildTable = idMatch.table,
                        ParentTable = idMatch.parent
                    });
            }
        }

        private HashSet<(string TableSchema, string TableName, string ColumnName)> GetFkLinkedColumns(
            IDbModel model, IReadOnlyCollection<DbForeignKey> foreignKeys)
        {
            var tablesByDbName = model.Tables
                .ToDictionary(t => (Schema: t.TableSchema, Name: t.DbName),
                    t => t,
                    new SchemaTableComparer());

            var linked = new HashSet<(string TableSchema, string TableName, string ColumnName)>(
                new SchemaTableColumnComparer());

            foreach (var fk in foreignKeys.Where(fk => !fk.IsComposite))
            {
                if (tablesByDbName.TryGetValue((fk.ChildTableSchema, fk.ChildTableName), out _))
                {
                    linked.Add((fk.ChildTableSchema, fk.ChildTableName, fk.ChildColumnNames[0]));
                }
            }

            return linked;
        }

        /// <summary>
        /// One prefix group's candidate parents keyed by the prefix-stripped singular name.
        /// A group lists bare DbNames, so the same name in two schemas lands in one group;
        /// the schema-aware index keeps <c>archive.app_order.customer_id</c> on
        /// <c>archive.app_customer</c> rather than whichever schema was read first.
        /// <c>Hidden</c> holds the names a hidden table has: a column that names one gets no
        /// link, rather than the same-named table of a shorter prefix.
        /// </summary>
        private sealed record PrefixLookup(
            PrefixGroup Group, SingleKeyTableIndex Tables, HashSet<(string Schema, string Name)> Hidden);

        private List<PrefixLookup> BuildPrefixLookups(IDbModel model)
        {
            static string MatchName(PrefixGroup group, IDbTable table)
                => DbModel.Pluralizer.Singularize(table.DbName.Substring(group.Prefix.Length));

            return _prefixGroups.Select(group => new PrefixLookup(
                group,
                new SingleKeyTableIndex(model.Tables
                    .Where(t => group.TableDbNames.Contains(t.DbName) && t.KeyColumns.Count() == 1)
                    .Select(t => (t, MatchName(group, t)))),
                model.HiddenTables
                    .Where(t => group.TableDbNames.Contains(t.DbName))
                    .Select(t => (t.TableSchema, MatchName(group, t)))
                    .ToHashSet(new SchemaTableComparer()))).ToList();
        }

        private static IEnumerable<(ColumnDto column, IDbTable table, IDbTable parent)> FindIdMatches(
            IDbModel model,
            SingleKeyTableIndex singleTables,
            List<PrefixLookup> prefixLookups,
            HashSet<(string TableSchema, string TableName, string ColumnName)> fkLinkedColumns)
        {
            // The table's own groups, longest prefix first, then the unprefixed names. A shorter
            // group still answers for what the longer one lacks: wp_2_comments.user_id names the
            // wp_users that every site of a WordPress network shares.
            IDbTable? FindParentTable(IDbTable ownerTable, ColumnDto column)
            {
                foreach (var lookup in prefixLookups)
                {
                    if (!lookup.Group.TableDbNames.Contains(ownerTable.DbName))
                        continue;
                    if (lookup.Hidden.Contains((ownerTable.TableSchema, column.NormalizedName)))
                        return null;
                    var match = lookup.Tables.Find(ownerTable.TableSchema, column.NormalizedName);
                    if (ReferenceEquals(match, ownerTable))
                    {
                        // wp_terms.term_id is the table's own key, no reference; app_cart_items.item_id
                        // is not, so it names a table outside this group.
                        if (column.IsPrimaryKey)
                            return null;
                        continue;
                    }
                    if (match != null)
                        return match;
                }

                return singleTables.Find(ownerTable.TableSchema, column.NormalizedName);
            }

            return model.Tables
                .SelectMany(table => table.Columns.Select(column => (table, column)))
                .Select(c => (c.table, c.column, parent: FindParentTable(c.table, c.column)))
                .Where(c => c.parent != null)
                .Where(c => string.Equals(c.column.NormalizedName, c.table.NormalizedName,
                    StringComparison.InvariantCultureIgnoreCase) == false)
                .Where(c => !fkLinkedColumns.Contains((c.table.TableSchema, c.table.DbName, c.column.ColumnName)))
                .Where(c => c.column.DataType == c.parent!.KeyColumns.First().DataType)
                .Select(c => (c.column, c.table, parent: c.parent!));
        }
    }
}
