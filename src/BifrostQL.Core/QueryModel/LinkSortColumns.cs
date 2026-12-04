using BifrostQL.Core.Model;

namespace BifrostQL.Core.QueryModel
{
    /// <summary>
    /// Sort members for the columns of a table's to-one (single-link) relationships:
    /// <c>&lt;link&gt;__&lt;column&gt;_asc</c> / <c>_desc</c>, for example
    /// <c>clients__name_asc</c> on <c>projects</c> sorts projects by their client's name.
    /// <para>The one home of the name map: the schema generator publishes it, and the SQL
    /// renderer and the read guards resolve sort tokens through it, so a published member and
    /// the column it sorts by cannot disagree.</para>
    /// <para>A name is left out when it would be ambiguous: when the table has its own column of
    /// that GraphQL name (the own column keeps the token) or when two links produce the same
    /// name. Polymorphic links (<see cref="TableLinkDto.TypePredicate"/>) are left out too, and
    /// so are the parent's hidden and blind-index columns, which its own sort enum leaves out.</para>
    /// </summary>
    public static class LinkSortColumns
    {
        /// <summary>Separates the link's field name from the parent column's GraphQL name.</summary>
        public const string Separator = "__";

        /// <summary>One sort member: <paramref name="Name"/> sorts by <paramref name="Column"/> of
        /// <paramref name="Link"/>'s parent table.</summary>
        public sealed record Target(string Name, string LinkName, TableLinkDto Link, ColumnDto Column);

        /// <summary>Every link sort member of <paramref name="table"/>, keyed by name (without the
        /// <c>_asc</c>/<c>_desc</c> suffix), in link then column order.</summary>
        public static IReadOnlyList<Target> For(IDbTable table)
        {
            var candidates = new List<Target>();
            foreach (var (linkName, link) in table.SingleLinks.OrderBy(l => l.Key, StringComparer.Ordinal))
            {
                if (link.TypePredicate is not null)
                    continue;
                foreach (var column in Schema.TableSchemaGenerator.PublishedColumns(link.ParentTable))
                    candidates.Add(new Target($"{linkName}{Separator}{column.GraphQlName}", linkName, link, column));
            }

            var duplicated = candidates.GroupBy(c => c.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            return candidates
                .Where(c => !duplicated.Contains(c.Name) && !table.GraphQlLookup.ContainsKey(c.Name))
                .ToList();
        }

        /// <summary>Resolves a sort member name (suffix already removed) to its link column.</summary>
        public static bool TryResolve(IDbTable? table, string name, out Target target)
        {
            target = null!;
            if (table is null || !name.Contains(Separator, StringComparison.Ordinal) || table.GraphQlLookup.ContainsKey(name))
                return false;
            var found = For(table).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
            if (found is null)
                return false;
            target = found;
            return true;
        }
    }
}
