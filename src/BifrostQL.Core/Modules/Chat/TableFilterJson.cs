using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// Writes a client filter (<see cref="ConnectorQuerySchema.ParseFilters"/>'s
    /// <see cref="TableFilter"/>) as the GraphQL filter JSON a table's
    /// <c>TableFilter&lt;Table&gt;Input</c> takes: <c>{ column: { _op: value } }</c>, an implicit
    /// AND across keys, and <c>and</c>/<c>or</c> arrays where one object cannot hold the
    /// predicates. A view spec carries this JSON so the client sends the model's filter as a
    /// GraphQL variable, never as text it builds from model input: the client and the chat tool
    /// read the same rows, and <see cref="TableFilter.FromObject"/> parses the JSON back into
    /// the same predicates.
    /// <para>Only the CLIENT filter is written. The security transformers (tenant, soft-delete,
    /// policy row scope) are not part of it: the client's GraphQL request runs them again under
    /// its own identity. Write the filter before the read runs, since a transformer pass
    /// combines its filters into the query's.</para>
    /// </summary>
    internal static class TableFilterJson
    {
        /// <summary>
        /// The filter as GraphQL filter JSON, or null for no filter. Throws
        /// <see cref="InvalidOperationException"/> for a shape a connector filter never has (a
        /// relationship traversal, a table-scoped search): a server fault, not model input.
        /// </summary>
        public static JsonObject? ToJson(TableFilter? filter) => filter is null ? null : Node(filter);

        private static JsonObject Node(TableFilter filter)
        {
            switch (filter.FilterType)
            {
                case FilterType.And when filter.And.Count > 0:
                    return Merge(filter.And) ?? Array("and", filter.And);
                case FilterType.Or when filter.Or.Count > 0:
                    return Array("or", filter.Or);
                case FilterType.Join when Leaf(filter) is { } leaf:
                    return new JsonObject { [leaf.Column] = new JsonObject { [leaf.Op] = leaf.Value } };
                default:
                    throw new InvalidOperationException(
                        $"A {filter.FilterType} filter node has no GraphQL filter JSON form.");
            }
        }

        private static JsonObject Array(string key, IEnumerable<TableFilter> children) =>
            new() { [key] = new JsonArray(children.Select(c => (JsonNode)Node(c)).ToArray()) };

        /// <summary>
        /// ANDed column predicates as one object (<c>{ a: { _gte: 1, _lt: 9 }, b: { _eq: 2 } }</c>),
        /// or null when any child is not a column predicate or two name the same column and
        /// operator, which one object cannot hold.
        /// </summary>
        private static JsonObject? Merge(IReadOnlyList<TableFilter> children)
        {
            var merged = new JsonObject();
            foreach (var child in children)
            {
                if (child.FilterType != FilterType.Join || Leaf(child) is not { } leaf)
                    return null;
                if (merged[leaf.Column] is not JsonObject operators)
                    merged[leaf.Column] = operators = new JsonObject();
                if (operators.ContainsKey(leaf.Op))
                    return null;
                operators[leaf.Op] = leaf.Value;
            }
            return merged;
        }

        private static (string Column, string Op, JsonNode? Value)? Leaf(TableFilter filter)
        {
            if (filter.Next is not { FilterType: FilterType.Relation } relation
                || relation.Next is not null
                || string.IsNullOrEmpty(filter.ColumnName)
                || !FilterOperators.IsColumnOperator(relation.RelationName))
                return null;
            return (filter.ColumnName, relation.RelationName, Value(relation.Value));
        }

        private static JsonNode? Value(object? value) =>
            value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), BifrostQL.Core.Utils.WireJson.Options);
    }
}
