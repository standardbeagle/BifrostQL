using System.Collections;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// Conservative estimates of the managed memory a session retains for a statement or a
    /// portal, so <see cref="PgWireOptions.MaxSessionStatementBytes"/> and
    /// <see cref="PgWireOptions.MaxSessionPortalBytes"/> bound what is actually held, not just
    /// the wire bytes. Counting only UTF-8 SQL bytes let an <c>IN (1,1,1,…)</c> list of about
    /// 1 MiB hold roughly 16× that in its cached parse (one boxed literal and list slot per two
    /// bytes of text), and let <c>Parse("s", "", 32767 OIDs)</c> hold 128 KiB charged 0.
    /// <para>Every constant over-estimates the 64-bit runtime's real cost (object header and
    /// method-table pointer 16 B, reference 8 B, a <c>List&lt;T&gt;</c> grows to at most twice its
    /// count), so an estimate is never below what is retained.</para>
    /// </summary>
    internal static class PgRetainedSize
    {
        /// <summary>A small object with a handful of reference or scalar fields.</summary>
        internal const long Node = 64;
        /// <summary>A boxed scalar literal (long, decimal, double, bool, DateTime, …).</summary>
        internal const long Boxed = 32;
        /// <summary>A list or array header.</summary>
        internal const long ListHeader = 32;
        /// <summary>One list slot, doubled for growth slack.</summary>
        internal const long Slot = 16;

        public static long String(string? value) => value is null ? 0 : 24 + 2L * value.Length;

        /// <summary>The SQL text (a UTF-16 string) plus its cached subset parse, if it parses.</summary>
        public static long Of(PgSql sql)
        {
            var total = Node + String(sql.Text);
            PgSelectStatement statement;
            try
            {
                statement = sql.Statement;
            }
            catch (PgQueryTranslationException)
            {
                return total + Node; // the cached parse failure
            }
            return total + Of(statement);
        }

        /// <summary>A parameter-type OID array as the statement keeps it.</summary>
        public static long Oids(int count) => ListHeader + 4L * count;

        public static long Of(PgSelectStatement statement)
        {
            var total = Node + Of(statement.From);
            total += ListHeader + Slot * statement.Columns.Count;
            foreach (var column in statement.Columns)
                total += Of(column);
            if (statement.Join is { } join)
                total += Node + Of(join.Table) + Of(join.Left) + Of(join.Right);
            total += ListHeader + Slot * statement.OrderBy.Count;
            foreach (var term in statement.OrderBy)
                total += Node + Of(term.Column);
            if (statement.Where is not null)
                total += Of(statement.Where);
            return total;
        }

        private static long Of(PgBoolExpr expr)
        {
            switch (expr)
            {
                case PgBoolCombine combine:
                {
                    var total = Node + ListHeader + Slot * combine.Terms.Count;
                    foreach (var term in combine.Terms)
                        total += Of(term);
                    return total;
                }
                case PgPredicate predicate:
                {
                    var total = Node + Of(predicate.Column) + Value(predicate.Value);
                    if (predicate.Values is { } values)
                    {
                        total += ListHeader + Slot * values.Count;
                        foreach (var value in values)
                            total += Value(value);
                    }
                    return total;
                }
                default:
                    return Node;
            }
        }

        private static long Of(PgTableRef table) => Node + String(table.Schema) + String(table.Name) + String(table.Alias);

        private static long Of(PgColumnRef column) => Node + String(column.Qualifier) + String(column.Name);

        private static long Value(object? value) => value switch
        {
            null => 0,
            string s => String(s),
            PgBoundParameter => Node,
            byte[] bytes => ListHeader + bytes.Length,
            IDictionary dictionary => DictionaryOf(dictionary),
            IEnumerable sequence => SequenceOf(sequence),
            _ => Boxed,
        };

        private static long SequenceOf(IEnumerable sequence)
        {
            var total = ListHeader;
            foreach (var item in sequence)
                total += Slot + Value(item);
            return total;
        }

        private static long DictionaryOf(IDictionary dictionary)
        {
            var total = Node + ListHeader;
            foreach (DictionaryEntry entry in dictionary)
                total += Node + Value(entry.Key) + Value(entry.Value);
            return total;
        }

        /// <summary>
        /// The translated plan a resolved portal keeps until it closes: the query tree the intent
        /// executes (columns, sort, filter with every bound or literal value, joins and linked
        /// queries), the result columns, and the intent's copy of the user context. An
        /// <c>IN (…)</c> list holds a second copy of its values here, one filter value per item.
        /// </summary>
        public static long Of(PgQueryPlan plan)
        {
            var total = Node + Node + Of(plan.Intent.Query);
            total += ListHeader + Slot * (long)plan.Columns.Count;
            foreach (var column in plan.Columns)
                total += String(column.Name) + String(column.DataType);
            if (plan.Intent.UserContext is { } userContext)
            {
                total += Node + ListHeader;
                foreach (var (key, value) in userContext)
                    total += Node + String(key) + Value(value);
            }
            return total;
        }

        private static long Of(GqlObjectQuery query)
        {
            var total = Node * 4 + String(query.SchemaName) + String(query.TableName) + String(query.FieldName)
                        + String(query.GraphQlName) + String(query.Alias) + String(query.Path);
            total += ListHeader + (Slot + Node * 2) * (long)query.ScalarColumns.Count;
            total += ListHeader + (Slot + Node * 2) * (long)query.AggregateColumns.Count;
            total += ListHeader;
            foreach (var sort in query.Sort)
                total += Slot + String(sort);
            total += ListHeader;
            foreach (var column in query.PredicateColumns)
                total += Slot + String(column);
            if (query.Filter is { } filter)
                total += Of(filter);
            total += ListHeader;
            foreach (var link in query.Links)
                total += Slot + Of(link);
            total += ListHeader;
            foreach (var join in query.Joins)
                total += Slot + Node * 2 + String(join.Name) + String(join.Alias)
                         + String(join.FromColumn) + String(join.ConnectedColumn)
                         + (join.ConnectedTable is { } connected && !ReferenceEquals(connected, query) ? Of(connected) : 0);
            return total;
        }

        private static long Of(TableFilter filter)
        {
            var total = Node + String(filter.ColumnName) + String(filter.RelationName) + Value(filter.Value);
            if (filter.Next is { } next)
                total += Of(next);
            total += ListHeader * 2 + Slot * (long)(filter.And.Count + filter.Or.Count);
            foreach (var term in filter.And)
                total += Of(term);
            foreach (var term in filter.Or)
                total += Of(term);
            return total;
        }

        /// <summary>
        /// Catalog rows a portal caches for Execute: one dictionary per row (header, buckets and
        /// entries) plus each cell's boxed or string value. Column-name keys are shared with the
        /// responder's column list and charged once per cell anyway, as an entry.
        /// </summary>
        public static long Of(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
        {
            var total = ListHeader + Slot * (long)rows.Count;
            foreach (var row in rows)
            {
                total += Node + ListHeader;
                foreach (var (_, value) in row)
                    total += Node + Value(value);
            }
            return total;
        }
    }
}
