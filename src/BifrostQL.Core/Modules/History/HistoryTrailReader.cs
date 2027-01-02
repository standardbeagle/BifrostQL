using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Modules.History
{
    /// <summary>
    /// What one caller reads of a tracked table's recorded values through its
    /// <c>&lt;table&gt;History</c> field: each value as a read of the row itself answers it. The
    /// values stand in the JSON cells (<c>before</c>, <c>after</c>, <c>entity_id</c>), as names in
    /// <c>changed_columns</c>, and in the history table's columns named after a tracked one (the
    /// tenant and auto-filter scope). The stored entry is never changed: it stays complete for the
    /// audit and is projected per caller on the wire.
    /// </summary>
    internal sealed class HistoryTrailReader
    {
        private const string PredicateRefusedMessage =
            "The trail cannot be filtered or sorted by a column that holds values you may not read. " +
            "Filter and sort by the other trail columns.";

        private readonly IDbTable _trackedTable;
        private readonly TablePolicy _policy;
        private readonly AppIdentity _identity;
        private readonly PolicyEvaluator _evaluator = new();
        private readonly HashSet<string> _unpublished;
        private readonly HashSet<string> _encrypted;
        private readonly HashSet<string> _guardRefused = new(StringComparer.OrdinalIgnoreCase);
        private readonly IReadOnlySet<string> _guardMasked = new HashSet<string>();

        /// <summary>
        /// The reader for one caller. <paramref name="transformers"/> are the host's, narrowed to the
        /// request's profile: their <see cref="IColumnReadGuard"/>s are asked about
        /// <paramref name="trackedTable"/>, as on a read of its rows.
        /// </summary>
        public HistoryTrailReader(
            IDbModel model, IDbTable trackedTable, IDictionary<string, object?> userContext, IFilterTransformers? transformers)
            : this(trackedTable, userContext)
        {
            if (transformers is null)
                return;
            var context = new QueryTransformContext
            {
                Model = model,
                UserContext = userContext,
                QueryType = QueryType.Standard,
                Path = trackedTable.GraphQlName,
                IsNestedQuery = false,
            };
            _guardRefused.UnionWith(trackedTable.Columns.Select(c => c.DbName));
            _guardRefused.ExceptWith(TableReadChain.ReadableColumnsOf(trackedTable, transformers, context).Select(c => c.DbName));
            _guardMasked = TableReadChain.MaskedColumnsOf(trackedTable, transformers, context);
        }

        private HistoryTrailReader(IDbTable trackedTable, IDictionary<string, object?> userContext)
        {
            _trackedTable = trackedTable;
            _policy = PolicyConfigCollector.FromTable(trackedTable);
            _identity = PolicyIdentity.FromUserContext(userContext);
            _unpublished = BlindIndexColumns.TargetsOf(trackedTable);
            _unpublished.UnionWith(trackedTable.Columns
                .Where(c => c.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                .Select(c => c.ColumnName));
            _encrypted = trackedTable.Columns
                .Where(c => !string.IsNullOrWhiteSpace(c.GetMetadataValue(MetadataKeys.Crypto.Encrypt)))
                .Select(c => c.ColumnName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whether some caller reads null for <paramref name="column"/> of
        /// <paramref name="historyTable"/> because a table recorded there withholds its column of
        /// that name. Such a field is nullable whatever the column's own constraint.
        /// </summary>
        public static bool MayBeWithheld(IDbModel model, IDbTable historyTable, ColumnDto column)
            => Schema.HistorySurface.IsHistoryTarget(model, historyTable)
               && model.Tables
                   .Where(tracked => tracked.ColumnLookup.ContainsKey(column.ColumnName)
                                     && ReferenceEquals(Schema.HistorySurface.ResolveReadTarget(model, tracked), historyTable))
                   .Select(tracked => new HistoryTrailReader(tracked, new Dictionary<string, object?>()))
                   .Any(reader => reader.Holds(column.ColumnName) == Content.TrackedValue
                                  && (!reader.IsPlain(column.ColumnName)
                                      || reader._policy.ReadDenyColumns.Contains(column.ColumnName)
                                      || reader._policy.ReadRequires.ContainsKey(column.ColumnName)));

        /// <summary>
        /// Refuses a client filter or sort on a trail column that holds a value this caller is not
        /// shown as stored: which entries match, and their order, would tell it.
        /// </summary>
        public void AssertPredicatesReadable(GqlObjectQuery query)
            => QueryTransformerService.CollectNodeColumns(query, (_, _) => { }, (historyTable, name) =>
            {
                if (string.IsNullOrWhiteSpace(name))
                    return;
                if (historyTable.ColumnLookup.TryGetValue(name, out var column)
                    || historyTable.GraphQlLookup.TryGetValue(name, out column))
                    name = column.ColumnName;
                if (!IsShownAsStored(name))
                    throw new BifrostExecutionError(PredicateRefusedMessage) { ErrorCode = BifrostExecutionError.AccessDeniedCode };
            });

        private bool IsShownAsStored(string trailColumn) => Holds(trailColumn) switch
        {
            Content.Image or Content.ColumnNames => _trackedTable.Columns.All(c => IsPlain(c.ColumnName)),
            Content.Key => _trackedTable.KeyColumns.All(c => IsPlain(c.ColumnName)),
            Content.TrackedValue => IsPlain(trailColumn),
            _ => true,
        };

        private bool IsPlain(string column) => Disposition(column) == ReadColumnDisposition.Allow && !_encrypted.Contains(column);

        /// <summary>
        /// The predicate that leaves out an update or a clear whose every changed column is withheld from this
        /// caller, or null when no column is. In SQL, so that the total and the pages count the
        /// entries the caller reads.
        /// </summary>
        public TableFilter? ShownEntries(IDbTable historyTable)
        {
            var withheld = _trackedTable.Columns
                .Select(c => c.ColumnName)
                .Where(name => Disposition(name) != ReadColumnDisposition.Allow)
                .SelectMany(StoredNames)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (withheld.Count == 0)
                return null;

            var changedColumns = historyTable.ColumnLookup[MetadataKeys.History.Column.ChangedColumns];
            var op = historyTable.ColumnLookup[MetadataKeys.History.Column.Op];
            var isJson = StringNormalizer.NormalizeType(changedColumns.DataType) is "json" or "jsonb";
            var namesAnother = TableFilter.ReadPredicate(historyTable, changedColumns.ColumnName, (dialect, parameters, column) =>
            {
                // The cell is a JSON array of names. With the withheld ones taken out, a quote is
                // left exactly when another name is.
                var names = isJson ? dialect.TextCast(column, changedColumns.DataType) : column;
                var bound = withheld.Select(name => parameters.AddParameter(name)).ToList();
                var rest = bound.Aggregate(names, (text, name) => $"REPLACE({text}, {name.Name}, '')");
                return new ParameterizedSql(
                    $"{column} IS NULL OR {names} NOT LIKE '%\"%' OR {rest} LIKE '%\"%'", bound);
            });
            return new TableFilter
            {
                FilterType = FilterType.Or,
                Or =
                {
                    TableFilter.CombineAnd(
                        TableFilterFactory.NotEquals(historyTable, op.ColumnName, UpdateOp),
                        TableFilterFactory.NotEquals(historyTable, op.ColumnName, HistoryErasure.ClearOp)),
                    namesAnother,
                },
            };
        }

        // How a name stands in the cell: as the writer serializes it, and as a database that
        // stores JSON in a type of its own writes it back, with only the needed escapes.
        private static IEnumerable<string> StoredNames(string column) => new[]
        {
            JsonSerializer.Serialize(column),
            JsonSerializer.Serialize(column, MinimalEscapes),
        };

        private static readonly string UpdateOp = MutationType.Update.ToString().ToLowerInvariant();

        private static readonly JsonSerializerOptions MinimalEscapes =
            new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>
        /// Rewrites the selected cells of <paramref name="results"/> in place for this caller. A
        /// column this caller is shown as stored is passed through unread, whatever its text.
        /// </summary>
        public void Project(
            GqlObjectQuery query,
            IDictionary<string, (IDictionary<string, int> index, IList<object?[]> data)> results,
            CryptoReadProjector cryptoRead)
        {
            if (!results.TryGetValue(query.KeyName, out var tableData))
                return; // No row result set selected (e.g. a total-only query).

            var cells = query.ScalarColumns
                .Select(c => (Column: c.DbDbName, Holds: Holds(c.DbDbName),
                    Ordinal: tableData.index.TryGetValue(c.GraphQlDbName, out var ordinal) ? ordinal : -1))
                .Where(c => c.Ordinal >= 0 && !IsShownAsStored(c.Column))
                .DistinctBy(c => c.Ordinal)
                .ToList();

            foreach (var row in tableData.data)
            {
                foreach (var (column, holds, ordinal) in cells)
                {
                    if (ordinal >= row.Length || row[ordinal] is null or DBNull)
                        continue;
                    row[ordinal] = holds switch
                    {
                        Content.ColumnNames => ProjectNames(row[ordinal]!),
                        Content.TrackedValue => ProjectValue(column, row[ordinal]!, cryptoRead),
                        _ => ProjectObject(row[ordinal]!, cryptoRead),
                    };
                }
            }
        }

        private enum Content { TrailFact, Image, Key, ColumnNames, TrackedValue }

        private Content Holds(string trailColumn)
        {
            bool Is(string name) => string.Equals(trailColumn, name, StringComparison.OrdinalIgnoreCase);
            if (Is(MetadataKeys.History.Column.Before) || Is(MetadataKeys.History.Column.After))
                return Content.Image;
            if (Is(MetadataKeys.History.Column.EntityId))
                return Content.Key;
            if (Is(MetadataKeys.History.Column.ChangedColumns))
                return Content.ColumnNames;
            return !MetadataKeys.History.HistoryColumns.Contains(trailColumn, StringComparer.OrdinalIgnoreCase)
                   && _trackedTable.ColumnLookup.ContainsKey(trailColumn)
                ? Content.TrackedValue
                : Content.TrailFact;
        }

        // A hidden or blind-index column is served to no caller, admins included.
        private ReadColumnDisposition Disposition(string column)
        {
            if (_unpublished.Contains(column) || _guardRefused.Contains(column))
                return ReadColumnDisposition.Refuse;
            var disposition = _evaluator.GetReadDisposition(_policy, column, _identity);
            return disposition == ReadColumnDisposition.Allow && _guardMasked.Contains(column)
                ? ReadColumnDisposition.Mask
                : disposition;
        }

        private object? ProjectValue(string column, object value, CryptoReadProjector cryptoRead)
            => Disposition(column) != ReadColumnDisposition.Allow ? null
                : _encrypted.Contains(column) ? cryptoRead.Project(_trackedTable, column, value)
                : value;

        // Mask: the value becomes null. Refuse: the key is dropped. A column the policy allows is
        // then decrypted or masked when it is encrypted. A cell with nothing to withhold is
        // returned byte for byte.
        private object ProjectObject(object cell, CryptoReadProjector cryptoRead)
        {
            if (Parse<Dictionary<string, JsonElement>>(cell) is not { } image)
                return cell;

            var projected = new Dictionary<string, object?>(image.Count, StringComparer.Ordinal);
            var changed = false;
            foreach (var (column, value) in image)
            {
                var disposition = Disposition(column);
                if (disposition == ReadColumnDisposition.Refuse)
                {
                    changed = true;
                    continue;
                }
                if (disposition == ReadColumnDisposition.Mask)
                {
                    projected[column] = null;
                    changed = true;
                }
                else if (_encrypted.Contains(column) && value.ValueKind == JsonValueKind.String)
                {
                    projected[column] = cryptoRead.Project(_trackedTable, column, value.GetString());
                    changed = true;
                }
                else
                {
                    projected[column] = value;
                }
            }

            return changed ? JsonSerializer.Serialize(projected) : cell;
        }

        private object ProjectNames(object cell)
        {
            if (Parse<List<string>>(cell) is not { } names)
                return cell;
            var shown = names.Where(name => Disposition(name) == ReadColumnDisposition.Allow).ToList();
            return shown.Count == names.Count ? cell : JsonSerializer.Serialize(shown);
        }

        private T? Parse<T>(object cell) where T : class
        {
            var json = cell.ToString();
            if (string.IsNullOrWhiteSpace(json))
                return null;
            try
            {
                return JsonSerializer.Deserialize<T>(json);
            }
            catch (JsonException)
            {
                // What cannot be parsed cannot be projected: refuse it rather than return it raw.
                throw new BifrostExecutionError(
                    $"A history image of '{_trackedTable.TableSchema}.{_trackedTable.DbName}' is not valid JSON, so " +
                    "its encrypted values cannot be projected. Refusing to return the raw image.");
            }
        }
    }
}
