using BifrostQL.Core.Model;

namespace BifrostQL.Core.QueryModel
{
    /// <summary>
    /// Sort members that read a related table:
    /// <list type="bullet">
    /// <item>For the columns of a table's to-one (single-link) relationships:
    /// <c>&lt;link&gt;__&lt;column&gt;_asc</c> / <c>_desc</c>, for example
    /// <c>clients__name_asc</c> on <c>projects</c> sorts projects by their client's name
    /// (<see cref="For"/>).</item>
    /// <item>For each to-many (multi-link) relationship, whether the row has at least one related
    /// row the caller can read: <c>&lt;link&gt;__exists_desc</c> puts rows with one first, for
    /// example <c>pins__exists_desc</c> on <c>projects</c> (<see cref="ExistsFor"/>). The related
    /// rows are scoped by their table's read filters, so a policy row scope on the child table
    /// (<c>person_id = {person_id}</c>) makes this "rows the caller has a related row for".</item>
    /// </list>
    /// <para>The one home of the name map: the schema generator publishes it, and the SQL
    /// renderer and the read guards resolve sort tokens through it, so a published member and
    /// the column it sorts by cannot disagree.</para>
    /// <para>A name is left out when it would be ambiguous: when the table has its own column of
    /// that GraphQL name (the own column keeps the token) or when two members of either kind
    /// produce the same name. Polymorphic to-one links (<see cref="TableLinkDto.TypePredicate"/>)
    /// are left out too, and so are the parent's hidden and blind-index columns, which its own
    /// sort enum leaves out. A polymorphic to-many link is offered: its existence test carries
    /// the discriminator, as the collection field does.</para>
    /// </summary>
    public static class LinkSortColumns
    {
        /// <summary>Separates the link's field name from the parent column's GraphQL name.</summary>
        public const string Separator = "__";

        /// <summary>The member stem after <see cref="Separator"/> for a to-many existence member.</summary>
        public const string ExistsStem = "exists";

        /// <summary>One sort member: <paramref name="Name"/> sorts by <paramref name="Column"/> of
        /// <paramref name="Link"/>'s parent table.</summary>
        public sealed record Target(string Name, string LinkName, TableLinkDto Link, ColumnDto Column);

        /// <summary>One existence sort member: <paramref name="Name"/> sorts by whether
        /// <paramref name="Link"/>'s child table holds a row for the outer row (1) or not (0).
        /// <paramref name="LinkName"/> is the link's key in <see cref="IDbTable.MultiLinks"/>.</summary>
        public sealed record ExistsTarget(string Name, string LinkName, TableLinkDto Link);

        /// <summary>Every link column sort member of <paramref name="table"/>, keyed by name (without
        /// the <c>_asc</c>/<c>_desc</c> suffix), in link then column order.</summary>
        public static IReadOnlyList<Target> For(IDbTable table) => Members(table).Columns;

        /// <summary>Every to-many existence sort member of <paramref name="table"/>
        /// (<c>&lt;link&gt;__exists</c>), in link order.</summary>
        public static IReadOnlyList<ExistsTarget> ExistsFor(IDbTable table) => Members(table).Exists;

        private static (List<Target> Columns, List<ExistsTarget> Exists) Members(IDbTable table)
        {
            var columns = new List<Target>();
            foreach (var (linkName, link) in table.SingleLinks.OrderBy(l => l.Key, StringComparer.Ordinal))
            {
                if (link.TypePredicate is not null)
                    continue;
                foreach (var column in Schema.TableSchemaGenerator.PublishedColumns(link.ParentTable))
                    columns.Add(new Target($"{linkName}{Separator}{column.GraphQlName}", linkName, link, column));
            }
            // Named for the collection field the client sees (a self-referencing link's
            // `<table>_children`), keyed for scoping by the link's own key.
            var exists = table.MultiLinks.OrderBy(l => l.Key, StringComparer.Ordinal)
                .Select(l => new ExistsTarget($"{l.Value.ChildFieldName}{Separator}{ExistsStem}", l.Key, l.Value))
                .ToList();

            var duplicated = columns.Select(c => c.Name).Concat(exists.Select(e => e.Name))
                .GroupBy(n => n, StringComparer.Ordinal)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            bool Keep(string name) => !duplicated.Contains(name) && !table.GraphQlLookup.ContainsKey(name);
            return (columns.Where(c => Keep(c.Name)).ToList(), exists.Where(e => Keep(e.Name)).ToList());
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

        /// <summary>Resolves a sort member name (suffix already removed) to its to-many existence member.</summary>
        public static bool TryResolveExists(IDbTable? table, string name, out ExistsTarget target)
        {
            target = null!;
            if (table is null || !name.EndsWith(Separator + ExistsStem, StringComparison.Ordinal) || table.GraphQlLookup.ContainsKey(name))
                return false;
            var found = ExistsFor(table).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
            if (found is null)
                return false;
            target = found;
            return true;
        }
    }
}
