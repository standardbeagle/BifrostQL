using System.Data.Common;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Modules;

/// <summary>
/// How rows read through a <see cref="TableReadChain"/> are projected. Every read
/// surface must state which it is; there is no default, because the two differ in
/// exactly the way that matters for encrypted columns.
/// </summary>
public enum ReadProjection
{
    /// <summary>
    /// The rows are returned to the caller. Encrypted columns are decrypted only for
    /// a caller holding the column's <c>unmask-role</c>, otherwise masked per its
    /// <c>mask</c> mode. Raw ciphertext never leaves.
    /// </summary>
    Client,

    /// <summary>
    /// The rows are consumed SERVER-SIDE ONLY and never reach the caller — currently
    /// the tree-sync state load, whose loaded row exists solely to be diffed against
    /// the submitted tree. Encrypted columns are decrypted regardless of caller role,
    /// because the comparison is between a submitted PLAINTEXT and a stored
    /// CIPHERTEXT: masking (or leaving the envelope) makes every comparison unequal,
    /// so an unchanged encrypted field is rewritten on every sync. A surface choosing
    /// this MUST NOT put the resulting values on any client-facing wire.
    /// </summary>
    InternalDiff,

    /// <summary>
    /// No value is projected: the surface asks only which rows and columns the caller may read. No
    /// data key is loaded (or made on first use), so an encrypted column's value would come back redacted.
    /// </summary>
    RulesOnly,
}

/// <summary>
/// THE read chain a surface must apply before its rows reach a caller: the combined
/// row filter (tenant / soft-delete / row-scope policy), the column read guard over
/// the projected columns, the column filter guard over any column used in a
/// predicate / GROUP BY / sort / distinct-discovery position, and the crypto read
/// projection over the returned values.
///
/// It exists because there were five hand-rolled copies of that chain and three of
/// them had drifted — <c>_table</c> returned policy-denied columns and raw
/// ciphertext, <c>_meta</c> and tree-sync applied only the ROW half, and the pivot
/// attached its GROUP BY columns in a read-only position so they never met the
/// filter guard. This type is the single funnel: same shape as
/// <c>.claude/rules/protocol-adapter-security.md</c> invariant 10, read from the
/// read-authorization side rather than the error-mapping side.
///
/// It decides NOTHING itself. Readability is whatever the registered
/// <see cref="IColumnReadGuard"/>s say, filterability whatever the
/// <see cref="IColumnFilterGuard"/>s say, row scope whatever
/// <see cref="IFilterTransformers.GetCombinedFilter"/> returns — no second
/// authorization rule is implemented here (invariant 4).
///
/// A new read surface should obtain its rows through <see cref="ReadRowsAsync"/> (or,
/// where the result set is not a row map, <see cref="ProjectValue"/>), because that is
/// the only path on which the crypto projection is applied. Reading a
/// <see cref="DbDataReader"/> directly bypasses it.
/// </summary>
public sealed class TableReadChain
{
    private readonly IFilterTransformers? _filterTransformers;
    private readonly QueryTransformContext? _transformContext;
    private readonly CryptoReadProjector _crypto;
    private readonly ReadProjection _projection;
    private IReadOnlyList<ColumnDto>? _readableColumns;
    private IReadOnlySet<string>? _maskedColumns;

    private TableReadChain(
        IDbTable table,
        IFilterTransformers? filterTransformers,
        QueryTransformContext? transformContext,
        CryptoReadProjector crypto,
        ReadProjection projection)
    {
        Table = table;
        _filterTransformers = filterTransformers;
        _transformContext = transformContext;
        _crypto = crypto;
        _projection = projection;
    }

    public IDbTable Table { get; }

    /// <summary>
    /// Builds the chain for one table from the request's services and user context.
    ///
    /// When no <see cref="IFilterTransformers"/> is registered the guard/row-filter
    /// halves degrade to "no restriction", matching how the rest of the read path
    /// behaves in lightweight hosts. The crypto projection is built REGARDLESS: with
    /// no <see cref="EnvelopeKeyManager"/> resolvable it redacts rather than
    /// returning the envelope, so a missing registration can never turn into a
    /// ciphertext leak.
    /// </summary>
    public static async ValueTask<TableReadChain> ForAsync(
        IServiceProvider? services,
        IDbModel model,
        IDbTable table,
        IDictionary<string, object?> userContext,
        ReadProjection projection,
        QueryType queryType = QueryType.Standard,
        string path = "",
        bool isNestedQuery = false,
        CancellationToken cancellationToken = default,
        TableFilter? requestFilter = null)
    {
        if (model is null) throw new ArgumentNullException(nameof(model));
        if (table is null) throw new ArgumentNullException(nameof(table));

        var context = userContext ?? new Dictionary<string, object?>();
        var filterTransformers = services?.GetService<IFilterTransformers>();

        var transformContext = new QueryTransformContext
        {
            Model = model,
            UserContext = context,
            QueryType = queryType,
            Path = string.IsNullOrEmpty(path) ? table.GraphQlName : path,
            IsNestedQuery = isNestedQuery,
            // The surface's own predicate, when it has one (a link download's link value), so a
            // transformer that judges the request's filter (Auth.LinkRead.TryScope) sees it.
            Filter = requestFilter,
        };

        // InternalDiff decrypts unconditionally, and the rows never leave the process.
        // Client projections use the caller's real roles.
        var keyManager = projection == ReadProjection.RulesOnly ? null : services?.GetService<EnvelopeKeyManager>();
        var crypto = projection == ReadProjection.InternalDiff
            ? await CryptoReadProjector.CreateUnmaskedAsync(model, keyManager, cancellationToken)
            : await CryptoReadProjector.CreateAsync(model, keyManager, PolicyIdentity.ExtractRoles(context), cancellationToken);
        crypto.EnsureReadable(table);

        return new TableReadChain(table, filterTransformers, transformContext, crypto, projection);
    }

    /// <summary>
    /// The combined tenant / soft-delete / row-scope-policy filter for this table, or
    /// null when nothing applies.
    /// </summary>
    public TableFilter? RowFilter =>
        _transformContext is null
            ? null
            // With no transformers registered the funnel still runs: what it enforces itself
            // (the approval queue's tenant scope) must not depend on DI composition.
            : (_filterTransformers ?? NoFilterTransformers).GetCombinedFilter(Table, _transformContext);

    private static readonly IFilterTransformers NoFilterTransformers = new FilterTransformersWrap();

    /// <summary>
    /// The subset of the table's columns the caller may read, decided entirely by the
    /// registered <see cref="IColumnReadGuard"/>s: the whole set is offered first, and
    /// only if that is rejected is each column offered alone to find which are denied.
    /// A guard's throw excludes the column — fail-closed, with the guard as the single
    /// authority. Use this where the surface has no client selection set to reject
    /// against; where it has one, use <see cref="AssertReadable"/> so a denied column
    /// aborts the query as the ordinary path does.
    /// </summary>
    public IReadOnlyList<ColumnDto> ReadableColumns => _readableColumns ??= ComputeReadableColumns();

    /// <summary>
    /// Throws when any of <paramref name="columnDbNames"/> may not be READ. Reject
    /// semantics, matching the ordinary query path. This is the REFUSE half only: a masked
    /// column (<c>read-requires</c>, <c>deny-mode: null</c>) passes, and its value becomes null
    /// in <see cref="ProjectValue"/> / <see cref="ReadRowsAsync"/>. A surface that reads the
    /// value with its own SQL must project it there.
    /// </summary>
    public void AssertReadable(IEnumerable<string> columnDbNames)
    {
        if (_filterTransformers is null || _transformContext is null)
            return;

        var names = Normalize(columnDbNames);
        if (names.Length == 0)
            return;

        foreach (var guard in _filterTransformers.OfType<IColumnReadGuard>())
            guard.AssertColumnsReadable(Table, names, _transformContext);
    }

    /// <summary>
    /// Throws when any of <paramref name="columnDbNames"/> may not be used in a
    /// PREDICATE position — WHERE, ORDER BY, GROUP BY, an aggregate, or a
    /// distinct-value discovery. Predicate columns must clear BOTH guards: a
    /// predicate on an unreadable column is a value oracle whether or not the column
    /// is projected, and an encrypted column's ciphertext must not be probeable.
    /// </summary>
    public void AssertPredicateColumns(IEnumerable<string> columnDbNames)
    {
        if (_filterTransformers is null || _transformContext is null)
            return;

        var names = Normalize(columnDbNames);
        if (names.Length == 0)
            return;

        // A masked column is selection-only: as a predicate it is a value
        // oracle, so it is refused exactly like a read deny.
        if (names.Any(MaskedColumns.Contains))
            throw new BifrostExecutionError(PolicyFilterTransformer.ColumnReadDeniedMessage)
            { ErrorCode = BifrostExecutionError.AccessDeniedCode };

        foreach (var guard in _filterTransformers.OfType<IColumnReadGuard>())
            guard.AssertColumnsReadable(Table, names, _transformContext);
        foreach (var guard in _filterTransformers.OfType<IColumnFilterGuard>())
            guard.AssertColumnsFilterable(Table, names, _transformContext);
    }

    /// <summary>
    /// The columns (DB names) the caller may SELECT but not READ on this table
    /// — the union of the registered <see cref="IColumnReadGuard.MaskedColumns"/>
    /// answers over the table's columns. The materialiser writes null for them.
    /// </summary>
    public IReadOnlySet<string> MaskedColumns => _maskedColumns ??= ComputeMaskedColumns();

    private IReadOnlySet<string> ComputeMaskedColumns()
    {
        if (_filterTransformers is null || _transformContext is null)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return MaskedColumnsOf(Table, _filterTransformers, _transformContext);
    }

    /// <summary>The columns of <paramref name="table"/> the registered guards mask for this caller.</summary>
    internal static IReadOnlySet<string> MaskedColumnsOf(
        IDbTable table, IFilterTransformers transformers, QueryTransformContext context)
    {
        var all = table.Columns.Select(c => c.DbName).ToArray();
        var masked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var guard in transformers.OfType<IColumnReadGuard>())
            foreach (var name in guard.MaskedColumns(table, all, context))
                masked.Add(name);
        return masked;
    }

    /// <summary>
    /// Projects one column value: null when the column is masked for this
    /// caller, decrypt/mask for an encrypted column per this chain's
    /// <see cref="ReadProjection"/>, pass-through otherwise.
    /// </summary>
    public object? ProjectValue(string columnDbName, object? raw) =>
        MaskedColumns.Contains(columnDbName) ? null : _crypto.Project(Table, columnDbName, raw);

    /// <summary>
    /// Projects every value of a materialized row in place and returns it.
    /// </summary>
    public Dictionary<string, object?> ProjectRow(Dictionary<string, object?> row)
    {
        if (row is null) throw new ArgumentNullException(nameof(row));
        foreach (var key in row.Keys.ToArray())
            row[key] = ProjectValue(key, row[key]);
        return row;
    }

    /// <summary>
    /// Executes <paramref name="command"/> and materializes its rows THROUGH the
    /// crypto projection. This is the only row-materialization a read surface should
    /// use: reading the <see cref="DbDataReader"/> itself skips the projection, which
    /// is how encrypted columns previously left as raw envelopes.
    /// </summary>
    public async Task<List<Dictionary<string, object?>>> ReadRowsAsync(
        DbCommand command,
        IEqualityComparer<string>? comparer = null,
        CancellationToken cancellationToken = default)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));

        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(ProjectRow(DbReaderExtensions.ReadRow(reader, comparer)));
        return rows;
    }

    private static string[] Normalize(IEnumerable<string> columnDbNames) =>
        (columnDbNames ?? Array.Empty<string>())
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private IReadOnlyList<ColumnDto> ComputeReadableColumns()
    {
        if (_filterTransformers is null || _transformContext is null)
            return Table.Columns.ToList();

        return ReadableColumnsOf(Table, _filterTransformers, _transformContext);
    }

    /// <summary>The columns of <paramref name="table"/> no registered guard refuses this caller.</summary>
    internal static IReadOnlyList<ColumnDto> ReadableColumnsOf(
        IDbTable table, IFilterTransformers transformers, QueryTransformContext context)
    {
        var all = table.Columns.ToList();
        var guards = transformers.OfType<IColumnReadGuard>().ToArray();
        if (guards.Length == 0)
            return all;

        // Fast path: ask about the whole table once. A table with no denied column —
        // the common case — costs one guard call instead of one per column.
        if (AllReadable(table, guards, context, all.Select(c => c.DbName).ToArray()))
            return all;

        var readable = new List<ColumnDto>();
        foreach (var column in all)
        {
            if (AllReadable(table, guards, context, new[] { column.DbName }))
                readable.Add(column);
        }
        return readable;
    }

    private static bool AllReadable(
        IDbTable table, IReadOnlyList<IColumnReadGuard> guards, QueryTransformContext context, string[] columns)
    {
        foreach (var guard in guards)
        {
            try
            {
                guard.AssertColumnsReadable(table, columns, context);
            }
            catch (BifrostExecutionError)
            {
                return false;
            }
        }
        return true;
    }
}
