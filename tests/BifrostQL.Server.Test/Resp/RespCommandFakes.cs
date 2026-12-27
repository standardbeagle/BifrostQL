using System.Collections;
using System.Globalization;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Resp;
using BifrostQL.Testing;
using NSubstitute;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>The tables the RESP command tests address, and a reply written on one line.</summary>
    internal static class RespFakes
    {
        /// <summary>One table of every key shape: integer, composite, decimal, and text with integer.</summary>
        public static IDbModel BuildModel() => ModelOf(
            FakeTable("users", Col("id", "int", 1, pk: true), Col("name", "varchar", 2), Col("tenant_id", "int", 3)),
            FakeTable("order_items", Col("order_id", "int", 1, pk: true), Col("line_no", "int", 2, pk: true), Col("sku", "varchar", 3)),
            FakeTable("prices", Col("id", "decimal", 1, pk: true), Col("label", "varchar", 2)),
            FakeTable("accounts", Col("id", "int", 1, pk: true), Col("holder", "varchar", 2), Col("ssn", "varchar", 3), Col("secret_note", "varchar", 4)),
            FakeTable("widgets", Col("id", "int", 1, pk: true), Col("name", "varchar", 2), Col("tenant_id", "int", 3)),
            FakeTable("parts", Col("region", "varchar", 1, pk: true), Col("part_no", "int", 2, pk: true), Col("label", "varchar", 3)));

        public static IDbModel ModelOf(params IDbTable[] tables)
        {
            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(tables);
            return model;
        }

        public static ColumnDto Col(string name, string type, int ordinal, bool pk = false) =>
            new() { ColumnName = name, GraphQlName = name, DataType = type, OrdinalPosition = ordinal, IsPrimaryKey = pk };

        public static IDbTable FakeTable(string name, params ColumnDto[] columns) => FakeTable(name, "dbo", name, columns);

        public static IDbTable FakeTable(string name, string schema, string graphQlName, params ColumnDto[] columns)
        {
            var t = Substitute.For<IDbTable>();
            t.DbName.Returns(name);
            t.GraphQlName.Returns(graphQlName);
            t.TableSchema.Returns(schema);
            t.Columns.Returns(columns);
            t.KeyColumns.Returns(columns.Where(c => c.IsPrimaryKey));
            return t;
        }

        /// <summary>A reply with the wire's own marks, so that a RESP2 nil and a RESP3 null, or an array and a map, stay apart.</summary>
        public static string Text(RespValue reply) => reply switch
        {
            RespSimpleString s => "+" + s.Value,
            RespError e => "-" + e.Message,
            RespInteger i => ":" + i.Value,
            RespBulkString { Value: null } => "$nil",
            RespBulkString s => "$" + Encoding.UTF8.GetString(s.Value),
            RespNull => "_",
            RespArray { Items: { } items } => "*[" + string.Join(", ", items.Select(Text)) + "]",
            RespMap map => "%{" + string.Join(", ", map.Entries.Select(e => $"{Text(e.Key)}: {Text(e.Value)}")) + "}",
            _ => throw new TestFaultException($"no command here replies {reply}."),
        };
    }

    /// <summary>
    /// Answers a read as the pipeline and the database would: it evaluates the query's filter, ANDs the
    /// tenant predicate onto it whatever the query says, sorts, limits, and returns the selected columns.
    /// A column a row does not hold stays absent, as one the policy dropped does. It records every intent.
    /// </summary>
    internal sealed class FakeReadExecutor(IDbModel model) : IQueryIntentExecutor
    {
        private static readonly Dictionary<string, Dictionary<string, object?>[]> Store = new(StringComparer.Ordinal)
        {
            ["users"] =
            [
                new() { ["id"] = 1, ["name"] = "alice", ["tenant_id"] = 1 },
                new() { ["id"] = 2, ["name"] = "bob", ["tenant_id"] = 1 },
                new() { ["id"] = 3, ["name"] = "carol", ["tenant_id"] = 2 },
            ],
            ["order_items"] =
            [
                new() { ["order_id"] = 10, ["line_no"] = 1, ["sku"] = "gadget" },
                new() { ["order_id"] = 10, ["line_no"] = 2, ["sku"] = "widget" },
            ],
            // Stored as 1 and 2.50 where the keys say "1.0" and "2.5".
            ["prices"] = [new() { ["id"] = 1m, ["label"] = "cheap" }, new() { ["id"] = 2.50m, ["label"] = "fair" }],
            // secret_note was dropped by the policy, ssn masked.
            ["accounts"] = [new() { ["id"] = 1, ["holder"] = "acme", ["ssn"] = "***" }],
            ["widgets"] = [.. new[] { 1, 1, 2, 1, 2 }.Select((tenant, i) => new Dictionary<string, object?> { ["id"] = i + 1, ["name"] = $"w{i + 1}", ["tenant_id"] = tenant })],
            ["parts"] =
            [
                new() { ["region"] = "us", ["part_no"] = 1, ["label"] = "a" },
                new() { ["region"] = "us", ["part_no"] = 2, ["label"] = "b" },
                new() { ["region"] = "eu", ["part_no"] = 1, ["label"] = "c" },
            ],
        };

        private static readonly Comparer<object?> Values = Comparer<object?>.Create(Compare);

        public List<QueryIntent> Intents { get; } = [];

        public Task<IDbModel> GetModelAsync(string? endpoint = null) => Task.FromResult(model);

        public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
        {
            Intents.Add(intent);
            var query = intent.Query;
            var rows = Store.GetValueOrDefault(query.DbTable.DbName, [])
                .Where(r => query.Filter is null || Matches(query.Filter, r))
                .Where(r => !r.TryGetValue("tenant_id", out var owner) || Compare(owner, intent.UserContext["tenantId"]) == 0);
            foreach (var token in Enumerable.Reverse(query.Sort))
                rows = token.EndsWith("_asc", StringComparison.Ordinal)
                    ? rows.OrderBy(r => r[token[..^4]], Values)
                    : throw new TestFaultException($"the fake does not sort by '{token}'.");
            var selected = query.ScalarColumns.Select(c => c.DbDbName).ToHashSet();
            return Task.FromResult(new QueryIntentResult
            {
                Sql = string.Empty,
                Rows = rows.Take(query.Limit ?? int.MaxValue)
                    .Select(r => (IReadOnlyDictionary<string, object?>)r.Where(c => selected.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value))
                    .ToList(),
            });
        }

        /// <summary>The intent as an expectation writes it: table, columns, filter, order, limit and identity.</summary>
        public static string Text(QueryIntent intent)
        {
            var q = intent.Query;
            return $"{q.DbTable.TableSchema}.{q.DbTable.DbName}({string.Join(",", q.ScalarColumns.Select(c => c.DbDbName))})"
                + (q.Filter is null ? "" : " where " + Text(q.Filter))
                + (q.Sort.Count == 0 ? "" : " by " + string.Join(",", q.Sort))
                + $" limit {Facts.Show(q.Limit)} as {Facts.Show(intent.UserContext)}";
        }

        private static string Text(TableFilter node) => node.FilterType switch
        {
            FilterType.And => "(" + string.Join(" and ", node.And.Select(Text)) + ")",
            FilterType.Or => "(" + string.Join(" or ", node.Or.Select(Text)) + ")",
            FilterType.Join when node.Next is { } leaf => $"{node.ColumnName} {leaf.RelationName} {Facts.Show(leaf.Value)}",
            _ => throw new TestFaultException($"the fake does not know the filter {node.FilterType}."),
        };

        private static bool Matches(TableFilter node, Dictionary<string, object?> row) => (node.FilterType, node.Next?.RelationName) switch
        {
            (FilterType.And, _) => node.And.All(child => Matches(child, row)),
            (FilterType.Or, _) => node.Or.Any(child => Matches(child, row)),
            (FilterType.Join, FilterOperators.Eq) => Compare(row[node.ColumnName], node.Next!.Value) == 0,
            (FilterType.Join, FilterOperators.Gt) => Compare(row[node.ColumnName], node.Next!.Value) > 0,
            (FilterType.Join, FilterOperators.In) => ((IEnumerable)node.Next!.Value!).Cast<object?>().Any(v => Compare(row[node.ColumnName], v) == 0),
            _ => throw new TestFaultException($"the fake does not evaluate {node.FilterType} {node.Next?.RelationName}."),
        };

        /// <summary>As SQL compares: numbers by value whatever their type and scale, else text.</summary>
        private static int Compare(object? a, object? b)
        {
            var (x, y) = (Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture));
            return decimal.TryParse(x, CultureInfo.InvariantCulture, out var m) && decimal.TryParse(y, CultureInfo.InvariantCulture, out var n)
                ? m.CompareTo(n)
                : string.CompareOrdinal(x, y);
        }
    }
}
