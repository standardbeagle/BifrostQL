using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using GraphQL;
using GraphQL.Resolvers;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Field resolver for the aggregate output types (<c>&lt;table&gt;_aggregate</c>
    /// and <c>&lt;table&gt;_aggregateFields</c>). Reads a field off the plain-data
    /// source produced by <see cref="AggregateTableResolver"/> — an
    /// <see cref="AggregateResultRow"/> (group key, <c>_count</c>, or an op group)
    /// or an <see cref="AggregateFields"/> (a value column). Stateless singleton;
    /// wired directly onto the aggregate type fields so it bypasses the join
    /// dispatcher (whose source contract is row/lookup readers, not these objects).
    /// </summary>
    public sealed class AggregateFieldResolver : IFieldResolver
    {
        /// <summary>The resolver for fields that carry no column type (counts, op groups, value columns).</summary>
        public static readonly AggregateFieldResolver Instance = new(null);

        /// <summary>Declared data type of each group-key column, by GraphQL field name; null on <see cref="Instance"/>.</summary>
        private readonly IReadOnlyDictionary<string, string>? _groupKeyTypes;

        private AggregateFieldResolver(IReadOnlyDictionary<string, string>? groupKeyTypes)
        {
            _groupKeyTypes = groupKeyTypes;
        }

        /// <summary>
        /// The resolver for one table's group row, which answers each group key in the column's own
        /// GraphQL type the way a row field does: a key whose field is a <c>String</c> but whose
        /// provider value is not (a <c>uuid</c> / <c>uniqueidentifier</c> read as a
        /// <see cref="Guid"/>, a <c>date</c> read as a <see cref="DateTime"/>) is answered as the
        /// same text a row read of that column gives (<see cref="StringScalarValue"/>).
        /// </summary>
        public static AggregateFieldResolver ForGroupRow(IDbTable table)
        {
            var types = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var column in AggregateSurface.GroupableColumns(table))
                types[column.GraphQlName] = column.EffectiveDataType;
            return new AggregateFieldResolver(types);
        }

        public ValueTask<object?> ResolveAsync(IResolveFieldContext context)
        {
            var name = context.FieldDefinition.Name;
            return context.Source switch
            {
                AggregateResultRow row => ValueTask.FromResult(ResolveRow(context, row, name)),
                AggregateFields fields => ValueTask.FromResult(fields.Values.GetValueOrDefault(name)),
                _ => throw new BifrostExecutionError(
                    $"Aggregate field '{name}' has no data for source type {context.Source?.GetType().FullName ?? "null"}."),
            };
        }

        private object? ResolveRow(IResolveFieldContext context, AggregateResultRow row, string name)
        {
            if (name == AggregateSurface.CountField)
                return row.Count;
            if (row.Ops.TryGetValue(name, out var opFields))
                return opFields;
            // A group-key field is present in GroupValues iff it was in groupBy (its
            // value may legitimately be null). Selecting a visible column NOT in
            // groupBy has no defined per-group value, so reject it rather than return
            // a silent null the caller would read as data.
            if (row.GroupValues.TryGetValue(name, out var groupValue))
                return StringScalarValue.ForField(context.FieldDefinition.ResolvedType, groupValue,
                    () => _groupKeyTypes?.GetValueOrDefault(name));
            throw new BifrostExecutionError(NotGroupedMessage(name));
        }

        /// <summary>The refusal of a column selected on a group row that it was not grouped by.</summary>
        internal static string NotGroupedMessage(string name)
            => $"Aggregate field '{name}' is not in groupBy; only grouped columns, _count, and selected _sum/_avg/_min/_max/_countDistinct may be read on a group row.";
    }
}
