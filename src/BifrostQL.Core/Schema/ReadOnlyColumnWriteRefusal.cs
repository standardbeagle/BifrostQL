using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using GraphQL;
using GraphQL.DI;
using GraphQL.Types;
using GraphQL.Validation;
using GraphQL.Validation.Errors;
using GraphQLParser;
using GraphQLParser.AST;

namespace BifrostQL.Core.Schema
{
    /// <summary>
    /// Says "read-only" when a GraphQL write names a column the table publishes but that write may
    /// not set: one <c>policy-write-deny</c> denies to every caller, a computed column, an identity
    /// column on insert, or a key in a set-update. Such a column is not in the input type
    /// (<see cref="TableSchemaGenerator.ColumnInputTypes"/>), so GraphQL validation refused it as
    /// an unknown field, which a client reads as a typo. This replaces that error with
    /// <c>Column '&lt;column&gt;' on '&lt;table&gt;' is read-only.</c>, <c>extensions.code</c>
    /// <see cref="BifrostExecutionError.ColumnReadOnlyCode"/> and <c>extensions.columns</c>, on every
    /// form whose input fields are columns: <c>insert</c>, <c>update</c>, <c>upsert</c>,
    /// <c>&lt;table&gt;_batch</c>, <c>delta</c>, <c>save</c>, <c>sync</c> and <c>updateWhere</c>,
    /// whether the value is written inline or sent as a variable.
    /// <para>
    /// It runs only after validation has failed, and never changes what is refused, only the
    /// words. The schema builder stays the single source of the row input shape: this asks the
    /// rule the builder emitted by, why a name is missing. A name is recognised only when the
    /// caller may read both the table and the column (<see cref="SchemaReadVisibility"/>, the data
    /// path's own evaluator, invariant 4). Any other name (one the caller may not read, a
    /// <c>visibility: hidden</c> or <c>blind-index</c> column, a column of a table the caller
    /// cannot see, a name that does not exist) keeps GraphQL.NET's own error, byte for byte, so
    /// the new text is no oracle for hidden columns (invariant 9). The replaced error is the
    /// validation error at the same argument or variable; when it also complained about another
    /// field there, that complaint returns once the read-only name is removed.
    /// </para>
    /// </summary>
    internal sealed class ReadOnlyColumnWriteRefusal : IConfigureExecution
    {
        private const string Site = nameof(ReadOnlyColumnWriteRefusal);

        /// <summary>The refusal's wire text: names only what the caller sent and may read.</summary>
        internal static string Message(string column, string table) =>
            $"Column '{column}' on '{table}' is read-only.";

        /// <summary>Outside the logging middleware (1000), so the log keeps GraphQL.NET's original error.</summary>
        public float SortOrder => 100f;

        public async Task<ExecutionResult> ExecuteAsync(ExecutionOptions options, ExecutionDelegate next)
        {
            var result = await next(options).ConfigureAwait(false);
            if (result.Executed || result.Errors is not { Count: > 0 } errors
                || !errors.Any(IsUnknownInputFieldCandidate))
                return result;

            var findings = Find(options);
            if (findings.Count == 0)
                return result;

            // Each validation error at an anchor that names a read-only column gives way to that
            // anchor's refusals, in the error's place; every other error stays as it was.
            var replaced = new ExecutionErrors();
            var emitted = new HashSet<Finding>();
            foreach (var error in errors)
            {
                var atAnchor = IsUnknownInputFieldCandidate(error) && error.Locations is { } locations
                    ? findings.Where(f => locations.Any(l => f.Anchor.Line == l.Line && f.Anchor.Column == l.Column)).ToList()
                    : new List<Finding>();
                if (atAnchor.Count == 0)
                {
                    replaced.Add(error);
                    continue;
                }
                foreach (var finding in atAnchor)
                {
                    if (emitted.Add(finding))
                        replaced.Add(ToError(finding));
                }
            }
            if (emitted.Count == 0)
                return result;
            result.Errors = replaced;
            return result;
        }

        /// <summary>The two GraphQL.NET errors an unknown input field raises: inline (5.6.1) and in a variable (5.8).</summary>
        private static bool IsUnknownInputFieldCandidate(ExecutionError error) =>
            error is ArgumentsOfCorrectTypeError or InvalidVariableError;

        private static ExecutionError ToError(Finding finding)
        {
            var refusal = BifrostErrorSink.Sanitized(
                Message(finding.Column.GraphQlName, finding.Table.GraphQlName),
                $"Write named read-only column {finding.Table.TableSchema}.{finding.Table.DbName}.{finding.Column.DbName} ({finding.InputType})",
                Site,
                BifrostExecutionError.ColumnReadOnlyCode);
            refusal = new BifrostExecutionError(refusal.Message)
            {
                ErrorCode = refusal.ErrorCode,
                Columns = new[] { finding.Column.GraphQlName },
            };
            var error = BifrostGraphQlError.From(refusal);
            error.AddLocation(finding.Anchor);
            return error;
        }

        private sealed record Finding(IDbTable Table, ColumnDto Column, string InputType, Location Anchor);

        private static List<Finding> Find(ExecutionOptions options)
        {
            var findings = new List<Finding>();
            if (options.Schema?.Mutation is not { } mutation || options.Query is not { Length: > 0 } query)
                return findings;
            if (options.Extensions is null
                || !options.Extensions.TryGetValue("model", out var modelValue)
                || modelValue is not IDbModel model)
                return findings;

            GraphQLDocument document;
            try
            {
                document = options.Document ?? Parser.Parse(query, new ParserOptions { Ignore = IgnoreOptions.Comments });
            }
            catch (Exception ex)
            {
                // Validation already parsed this text, so a second parse that fails is a bug; the
                // original errors stand.
                BifrostErrorSink.Handled(Site, "Re-parsing a document that failed validation threw", ex);
                return findings;
            }

            var walker = new Walker(model, query, options.UserContext as IDictionary<string, object?>
                ?? new Dictionary<string, object?>(), options.Variables, findings);
            var fragments = document.Definitions.OfType<GraphQLFragmentDefinition>()
                .GroupBy(f => f.FragmentName.Name.StringValue, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var operation in document.Definitions.OfType<GraphQLOperationDefinition>())
            {
                if (operation.Operation != OperationType.Mutation)
                    continue;
                if (!string.IsNullOrEmpty(options.OperationName)
                    && !string.Equals(operation.Name?.StringValue, options.OperationName, StringComparison.Ordinal))
                    continue;
                walker.Operation = operation;
                walker.WalkSelections(mutation, operation.SelectionSet, fragments, new HashSet<string>(StringComparer.Ordinal));
            }
            return findings;
        }

        private sealed class Walker
        {
            private readonly string _query;
            private readonly IDictionary<string, object?> _userContext;
            private readonly Inputs? _variables;
            private readonly List<Finding> _findings;
            private readonly Dictionary<string, (IDbTable Table, Func<ColumnDto, RowInputExclusion> Exclusion)> _columnInputs = new(StringComparer.Ordinal);
            private readonly Dictionary<IDbTable, VisibleTable?> _visible = new();

            public GraphQLOperationDefinition? Operation { get; set; }

            public Walker(IDbModel model, string query, IDictionary<string, object?> userContext, Inputs? variables, List<Finding> findings)
            {
                _query = query;
                _userContext = userContext;
                _variables = variables;
                _findings = findings;
                foreach (var table in model.Tables)
                {
                    foreach (var (typeName, exclusion) in TableSchemaGenerator.ColumnInputTypes(table))
                        _columnInputs.TryAdd(typeName, (table, exclusion));
                }
            }

            public void WalkSelections(IObjectGraphType mutation, GraphQLSelectionSet? selectionSet,
                IReadOnlyDictionary<string, GraphQLFragmentDefinition> fragments, HashSet<string> seenFragments)
            {
                if (selectionSet is null)
                    return;
                foreach (var selection in selectionSet.Selections)
                {
                    switch (selection)
                    {
                        case GraphQLField field:
                            WalkField(mutation, field);
                            break;
                        case GraphQLInlineFragment inline:
                            WalkSelections(mutation, inline.SelectionSet, fragments, seenFragments);
                            break;
                        case GraphQLFragmentSpread spread
                            when fragments.TryGetValue(spread.FragmentName.Name.StringValue, out var fragment)
                                 && seenFragments.Add(spread.FragmentName.Name.StringValue):
                            WalkSelections(mutation, fragment.SelectionSet, fragments, seenFragments);
                            break;
                    }
                }
            }

            private void WalkField(IObjectGraphType mutation, GraphQLField field)
            {
                if (field.Arguments is null || mutation.GetField(field.Name.StringValue) is not { } fieldType)
                    return;
                foreach (var argument in field.Arguments.Items)
                {
                    if (fieldType.Arguments?.Find(argument.Name.StringValue)?.ResolvedType is not { } argumentType)
                        continue;
                    WalkLiteral(argument.Value, argumentType, LocationOf(argument));
                }
            }

            private void WalkLiteral(GraphQLValue value, IGraphType type, Location anchor)
            {
                type = Unwrap(type);
                switch (value)
                {
                    case GraphQLVariable variable:
                        WalkVariable(variable, type);
                        return;
                    case GraphQLListValue list when type is ListGraphType listType && listType.ResolvedType is { } itemType:
                        foreach (var item in list.Values ?? new List<GraphQLValue>())
                            WalkLiteral(item, itemType, anchor);
                        return;
                    case GraphQLObjectValue when type is ListGraphType single && single.ResolvedType is { } elementType:
                        // Input coercion accepts one value where a list is expected.
                        WalkLiteral(value, elementType, anchor);
                        return;
                    case GraphQLObjectValue obj when type is IInputObjectGraphType inputType:
                        foreach (var field in obj.Fields ?? new List<GraphQLObjectField>())
                        {
                            var name = field.Name.StringValue;
                            if (inputType.GetField(name) is { ResolvedType: { } fieldType })
                                WalkLiteral(field.Value, fieldType, anchor);
                            else
                                Recognise(inputType, name, anchor);
                        }
                        return;
                }
            }

            private void WalkVariable(GraphQLVariable variable, IGraphType type)
            {
                var name = variable.Name.StringValue;
                var definition = Operation?.Variables?.Items.FirstOrDefault(v =>
                    string.Equals(v.Variable.Name.StringValue, name, StringComparison.Ordinal));
                if (definition is null || _variables is null || !_variables.TryGetValue(name, out var value))
                    return;
                WalkRuntime(value, type, LocationOf(definition));
            }

            private void WalkRuntime(object? value, IGraphType type, Location anchor)
            {
                type = Unwrap(type);
                if (value is null)
                    return;
                if (type is ListGraphType listType && listType.ResolvedType is { } itemType)
                {
                    if (value is IEnumerable items && value is not string && !IsObject(value))
                    {
                        foreach (var item in items)
                            WalkRuntime(item, itemType, anchor);
                    }
                    else
                    {
                        WalkRuntime(value, itemType, anchor);
                    }
                    return;
                }
                if (type is not IInputObjectGraphType inputType)
                    return;
                foreach (var (name, fieldValue) in Entries(value))
                {
                    if (inputType.GetField(name) is { ResolvedType: { } fieldType })
                        WalkRuntime(fieldValue, fieldType, anchor);
                    else
                        Recognise(inputType, name, anchor);
                }
            }

            private static bool IsObject(object value) =>
                value is IReadOnlyDictionary<string, object?> or IDictionary<string, object?>;

            private static IEnumerable<(string Name, object? Value)> Entries(object value) => value switch
            {
                IReadOnlyDictionary<string, object?> map => map.Select(kv => (kv.Key, kv.Value)),
                IDictionary<string, object?> map => map.Select(kv => (kv.Key, kv.Value)),
                _ => Array.Empty<(string, object?)>(),
            };

            /// <summary>
            /// Records <paramref name="name"/> when it is a column the row input type of
            /// <paramref name="inputType"/> left out as read-only and the caller may read; any
            /// other unknown name is left to GraphQL.NET's own error.
            /// </summary>
            private void Recognise(IInputObjectGraphType inputType, string name, Location anchor)
            {
                if (inputType.Name is not { } typeName || !_columnInputs.TryGetValue(typeName, out var target))
                    return;
                var table = target.Table;
                var column = table.Columns
                    .FirstOrDefault(c => string.Equals(c.GraphQlName, name, StringComparison.Ordinal));
                if (column is null)
                    return;
                // Only the reasons that mean "the database or the policy owns this value";
                // hidden and blind-index columns are not published, so they stay unknown.
                if (target.Exclusion(column) is not
                    (RowInputExclusion.WriteDenied or RowInputExclusion.Computed or RowInputExclusion.Identity or RowInputExclusion.Key))
                    return;
                if (VisibleOf(table) is not { } visible || !visible.HasColumn(column.DbName))
                    return;
                if (_findings.Any(f => f.Table == table && f.Column == column
                        && f.Anchor.Line == anchor.Line && f.Anchor.Column == anchor.Column))
                    return;
                _findings.Add(new Finding(table, column, typeName, anchor));
            }

            private VisibleTable? VisibleOf(IDbTable table)
            {
                if (!_visible.TryGetValue(table, out var visible))
                    _visible[table] = visible = SchemaReadVisibility.ProjectTable(table, _userContext);
                return visible;
            }

            private Location LocationOf(ASTNode node) => Location.FromLinearPosition(_query, node.Location.Start);

            private static IGraphType Unwrap(IGraphType type) =>
                type is NonNullGraphType nonNull && nonNull.ResolvedType is { } inner ? inner : type;
        }
    }
}
