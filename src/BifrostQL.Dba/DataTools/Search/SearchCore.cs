using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Catalog;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.DataTools.ColumnSearch;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.DataTools.Search;

/// <summary>
/// One catalog read of the search's inventory: constant SQL returning kind, sub-kind, schema,
/// table, name, detail, definition and comment. <see cref="Optional"/> reads that the engine
/// refuses (a view this version lacks, a permission) become a partial note naming
/// <see cref="What"/>; the others fail the search.
/// </summary>
internal sealed record InventoryQuery(string What, string Sql, bool Optional = false);

/// <summary>
/// The whole-database search shared by the four engines. Each engine supplies its inventory
/// queries (schemas, tables, views, indexes, constraints, routines, triggers, sequences, types);
/// the columns come from the engine's <see cref="ColumnSearchCore"/>, so the search and the
/// column search read the same catalog SELECT. Matching, ordering and facets are
/// <see cref="SearchMatcher"/>'s; row data is <see cref="ContentSql"/>'s, behind the size gate.
/// </summary>
public abstract class SearchCore : IDbaSearch
{
    protected SearchCore(ColumnSearchCore columns) => Columns = columns;

    /// <summary>The engine's column search, whose catalog SELECT is the column inventory.</summary>
    public ColumnSearchCore Columns { get; }

    internal abstract IReadOnlyList<InventoryQuery> Inventory { get; }

    /// <summary>A text column as an expression LOWER() and LIKE accept (SQL Server's legacy text types need a cast).</summary>
    protected internal virtual string TextExpr(ColumnDto column, string quoted) => quoted;

    public const string NoTermsReason = "Row data is searched for plain words and content: terms.";
    public const string OffReason = "Row data is not searched (-content, or a kind: filter leaves it out).";

    public static string TooLargeReason(long bytes, bool atLeast, long limit) =>
        $"Content search is off: {(atLeast ? "over " : "")}{DbaCatalogKit.Bytes(bytes)} is over the {DbaCatalogKit.Bytes(limit)} limit. Add in:<table> to search one table's rows.";

    public static string SizeUnknownReason(string why) =>
        $"Content search is off: {why}. Add in:<table> to search one table's rows.";

    public const string TableTimeoutNote = "This table did not answer in time; its rows were not searched.";
    public const string TableRefusedNote = "The database could not search this table's rows.";

    public async Task<DbaSection<DbaSearchResult>> SearchAsync(
        DbaSession session, IDbModel model, DbaSearchRequest request, DbaSearchGate gate, CancellationToken ct)
    {
        var missing = new List<DbaUnavailable>();
        var objects = await ReadInventoryAsync(session, model, missing, ct);
        var matches = SearchMatcher.Run(objects, request);
        var content = await ContentAsync(session, model, request, gate, ct);
        var hits = matches.Take(request.Limit).Select(SearchMatcher.Hit).ToList();
        var result = new DbaSearchResult(hits, matches.Count, matches.Count > request.Limit,
            SearchMatcher.Facets(matches, content.Hits), content);
        return DbaSection<DbaSearchResult>.PartialOf(result, DbaCatalogKit.Distinct(missing));
    }

    // ---- inventory ----------------------------------------------------------------------

    internal async Task<List<SearchObject>> ReadInventoryAsync(DbaSession session, IDbModel model, List<DbaUnavailable> missing, CancellationToken ct)
    {
        const int ceiling = DbaSearchRequest.InventoryCeiling;
        var objects = new List<SearchObject>();

        var (columns, cut) = await Columns.ReadInventoryAsync(session, model, ceiling, ct);
        if (cut)
            missing.Add(Cut("columns"));
        foreach (var (hit, comment) in columns)
        {
            var fk = hit.FkTo is { } to ? $"→ {to.Table}.{to.Column}" : null;
            // The type travels in DataType; the detail line is what else the column search showed.
            var detail = string.Join(" · ", new[] { fk, hit.Label is { } label ? $"label: {label}" : null }.Where(s => !string.IsNullOrEmpty(s)));
            objects.Add(new SearchObject(SearchKinds.Column, hit.IsPk ? "key" : null, hit.Schema, hit.Table, hit.Column,
                detail.Length == 0 ? null : detail, null, comment, hit.DataType, hit.Family, hit.HiddenInApi, hit.GraphQlTable));
        }

        await using var conn = await session.OpenAsync(ct);
        foreach (var query in Inventory)
        {
            try
            {
                var (rows, truncated) = await ReadCappedAsync(session, conn, query.Sql, ceiling, ct);
                if (truncated)
                    missing.Add(Cut(query.What));
                objects.AddRange(rows.Select(o => WithModel(model, o)));
            }
            catch (DbException ex) when (query.Optional && DbaCatalogKit.Refused(ex, session.Engine, out var code))
            {
                missing.Add(new DbaUnavailable(code, $"{Capitalize(query.What)} are not listed: the database refused to read them.", null, DbaFeatures.Search));
            }
        }
        return objects;
    }

    private static DbaUnavailable Cut(string what) => DbaUnavailable.NotApplicable(DbaFeatures.Search,
        $"The catalog has more than {DbaSearchRequest.InventoryCeiling.ToString("N0", CultureInfo.InvariantCulture)} {what}; the search read the first ones only.");

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static async Task<(List<SearchObject> Rows, bool Truncated)> ReadCappedAsync(
        DbaSession session, DbConnection conn, string sql, int ceiling, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, sql);
        var rows = new List<SearchObject>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var row = new DbaCatalogKit.Row(reader);
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == ceiling)
                return (rows, true);
            rows.Add(new SearchObject(
                row.StrOr(0, ""), row.Str(1), row.StrOr(2, ""), row.Str(3), row.StrOr(4, ""),
                row.Str(5), row.Str(6), row.Str(7)));
        }
        return (rows, false);
    }

    /// <summary>The model's view of the object's table: hidden from the API, and its GraphQL name.</summary>
    private static SearchObject WithModel(IDbModel model, SearchObject o)
    {
        if (o.ScopeTable is not { } tableName)
            return o;
        var table = DataToolsModel.FindTable(model, o.Schema, tableName);
        if (table is null)
            return o;
        var hidden = DataToolsModel.IsHidden(model, table);
        return o with { HiddenInApi = hidden, GraphQlTable = hidden ? null : table.GraphQlName };
    }

    // ---- content ------------------------------------------------------------------------

    private static DbaSearchContent NotRun(string state, string? reason, long? bytes, long limit) =>
        new(state, reason, bytes, limit, 0, 0, false, false, [], []);

    internal async Task<DbaSearchContent> ContentAsync(DbaSession session, IDbModel model, DbaSearchRequest request, DbaSearchGate gate, CancellationToken ct)
    {
        var options = gate.Options;
        var limit = options.ContentSizeLimitBytes;
        var wanted = request.Content
            && (request.Kinds.Count == 0 || request.Kinds.Contains(SearchKinds.Content))
            && !request.ExcludeKinds.Contains(SearchKinds.Content);
        if (!wanted)
            return NotRun("off", OffReason, null, limit);
        if (!ContentSql.HasTerms(request))
            return NotRun("no-terms", NoTermsReason, null, limit);

        long? bytes = null;
        // An in: names the tables to read: no whole-database gate, each still capped per table.
        if (request.Tables.Count == 0)
        {
            var size = await gate.MeasureAsync(session, ct);
            bytes = size.Bytes;
            if (size.Bytes is not { } measured)
                return NotRun("size-unknown", SizeUnknownReason(size.Unknown ?? "the database size could not be read"), null, limit);
            if (measured > limit || size.AtLeast)
                return NotRun("too-large", TooLargeReason(measured, size.AtLeast, limit), measured, limit);
        }

        var tables = model.Tables.Concat(request.IncludeHidden ? model.HiddenTables : [])
            .Where(t => SearchMatcher.InScope(request, t.TableSchema, t.DbName))
            .Where(t => request.IncludeHidden || !DataToolsModel.IsHidden(model, t))
            // A view repeats its base tables' rows (and may be costly to read): read only when in: names it.
            .Where(t => request.Tables.Count > 0 || !IsView(t))
            .DistinctBy(t => (t.TableSchema, t.DbName))
            .OrderBy(t => t.TableSchema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.DbName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var plans = new List<ContentPlan>();
        foreach (var table in tables)
        {
            var visible = table.Columns.OrderBy(c => c.OrdinalPosition)
                .Where(c => request.IncludeHidden || !DataToolsModel.IsHidden(c))
                .ToList();
            if (ContentSql.Plan(session.Engine, session.Dialect, table, visible, request, options.ContentRowsPerTable, TextExpr) is { } plan)
                plans.Add(plan);
        }

        var hits = new List<DbaContentHit>();
        var summaries = new List<DbaContentTable>();
        var searched = 0;
        var timedOut = false;
        var truncated = false;
        // The budget is read from the options' clock twice: between tables (the elapsed time, so
        // the search stops before the next table once it is spent) and during a table's read
        // (the token, so a statement in flight is cancelled when it runs out).
        var clock = options.Clock;
        var started = clock.GetTimestamp();
        using var budget = new CancellationTokenSource(options.ContentBudget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        await using var conn = await session.OpenAsync(ct);
        foreach (var plan in plans)
        {
            if (hits.Count >= options.ContentMaxHits)
            {
                truncated = true;
                break;
            }
            if (budget.IsCancellationRequested || clock.GetElapsedTime(started) >= options.ContentBudget)
            {
                timedOut = true;
                break;
            }
            try
            {
                var (rows, more) = await ReadContentAsync(session, conn, plan, model, request, options, linked.Token);
                searched++;
                var room = options.ContentMaxHits - hits.Count;
                if (rows.Count > room)
                {
                    rows = rows.Take(room).ToList();
                    more = true;
                    truncated = true;
                }
                hits.AddRange(rows);
                if (rows.Count > 0 || more)
                    summaries.Add(new DbaContentTable(plan.Table.TableSchema, plan.Table.DbName, rows.Count, more, null));
            }
            catch (Exception ex) when (ex is OperationCanceledException or DbException
                && budget.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                timedOut = true;
                break;
            }
            catch (DbException ex) when (!ct.IsCancellationRequested)
            {
                searched++;
                var timeout = DbaErrorClassifier.TryUnavailable(ex, session.Engine, DbaFeatures.Search, out var why) && why.Code == DbaReasonCode.Timeout;
                BifrostErrorSink.Handled(nameof(SearchCore),
                    $"content search of {plan.Table.TableSchema}.{plan.Table.DbName} failed; reported as a note.", ex);
                summaries.Add(new DbaContentTable(plan.Table.TableSchema, plan.Table.DbName, 0, false, timeout ? TableTimeoutNote : TableRefusedNote));
            }
        }
        return new DbaSearchContent("searched", null, bytes, limit, searched, plans.Count, timedOut, truncated, hits, summaries);
    }

    private static bool IsView(IDbTable table) =>
        table is DbTable { TableType: { } type } && type.Equals("VIEW", StringComparison.OrdinalIgnoreCase);

    private static async Task<(List<DbaContentHit> Rows, bool More)> ReadContentAsync(
        DbaSession session, DbConnection conn, ContentPlan plan, IDbModel model, DbaSearchRequest request, DbaSearchOptions options, CancellationToken ct)
    {
        await using var cmd = session.Command(conn, plan.Sql);
        cmd.CommandTimeout = options.ContentStatementTimeoutSeconds;
        foreach (var (name, value) in plan.Parameters)
            DbaSession.Param(cmd, name, value);

        var terms = request.Clauses.Where(c => !c.Negated).SelectMany(c => c.AnyOf).Where(ContentSql.IsText).ToList();
        var hidden = DataToolsModel.IsHidden(model, plan.Table);
        var rows = new List<DbaContentHit>();
        var more = false;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == options.ContentRowsPerTable)
            {
                more = true;
                break;
            }
            var keyValues = new object?[plan.Keys.Count];
            for (var i = 0; i < plan.Keys.Count; i++)
                keyValues[i] = DbCell.Read(reader, i);

            ContentColumn? column = null;
            object? value = null;
            DbaSearchAtom? atom = null;
            for (var i = 0; i < plan.Columns.Count && column is null; i++)
            {
                var v = DbCell.Read(reader, plan.Keys.Count + i);
                var match = terms.FirstOrDefault(t => ContentSql.ValueMatches(session.Engine, plan.Columns[i], v, t));
                if (match is not null)
                    (column, value, atom) = (plan.Columns[i], v, match);
            }
            if (column is null)
            {
                // The database matched under its own collation; name the first column with a value.
                for (var i = 0; i < plan.Columns.Count && column is null; i++)
                {
                    var v = DbCell.Read(reader, plan.Keys.Count + i);
                    if (v is not null and not DBNull)
                        (column, value) = (plan.Columns[i], v);
                }
                column ??= plan.Columns[0];
            }

            var text = column.Compare == ContentCompare.Text
                ? SearchMatcher.Snippet(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", atom?.Text ?? "") ?? ""
                : DataValues.Text(value);
            var key = plan.Keys.Select((k, i) => new DbaContentKey(k.DbName, k.GraphQlName, DataValues.ToWire(keyValues[i]))).ToList();
            rows.Add(new DbaContentHit(plan.Table.TableSchema, plan.Table.DbName, column.Column.DbName, column.Family, text,
                DataValues.KeyText(keyValues), key, hidden ? null : plan.Table.GraphQlName));
        }
        return (rows, more);
    }
}
