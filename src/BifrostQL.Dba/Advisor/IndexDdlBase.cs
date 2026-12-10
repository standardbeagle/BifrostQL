using System.Data.Common;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// The create/drop-index half of the DDL renderer (spec 2f "Preview and apply"), shared by the four
/// <c>Ddl/&lt;Engine&gt;IndexDdl</c> parts. Create renders a stored suggestion (never client-sent
/// columns): the table is re-resolved from its ref, every column is re-read from the catalog and
/// quoted by the dialect, the name is the generated one. Drop renders indexes addressed by ref,
/// refusing primary keys, clustered indexes and indexes that back a constraint. The per-object
/// write permission is checked here; the connection-level gate is the renderer's.
/// </summary>
public abstract class IndexDdlBase : IDbaDdlActions
{
    public const string TableChangedMessage = "The table changed since this advice was made. Analyze again, then preview it.";
    public const string WrongTargetMessage = "create-index targets the table of its suggestion.";
    public const string ConstraintMessage = "This index is a primary key, the table itself, or backs a constraint: drop the constraint instead.";
    public const string LargeIndexWarning = "This index is estimated at over 1 GB: the build reads the whole table and needs that much free space.";

    protected abstract IAdvisorCatalog Catalog { get; }

    /// <summary>Statements that create the index, plus whether they run in a transaction and warnings.</summary>
    protected abstract (IReadOnlyList<string>, bool) Create(
        DbaSession session, AdvisorTable table, string name, IReadOnlyList<DbaIndexKeyColumn> keys, IReadOnlyList<string> includes,
        DbaIndexFilter? filter, DbaDdlOptions options, bool readMostly, List<string> warnings);

    protected abstract (IReadOnlyList<string>, bool) Drop(
        DbaSession session, IReadOnlyList<(AdvisorTable Table, AdvisorIndex Index)> indexes, DbaDdlOptions options, List<string> warnings);

    /// <summary>Whether the login may change this table's indexes, beyond the connection-level answer; null reason = yes.</summary>
    protected virtual Task<string?> ObjectPermissionAsync(DbaSession session, DbConnection conn, AdvisorTable table, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    public async Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct)
    {
        var warnings = new List<string>();
        await using var conn = await session.OpenAsync(ct);
        if (request.Action == "create-index")
        {
            var stored = DbaSuggestionStore.Get(session.ConnectionKey, request.SuggestionId);
            if (request.Targets.Count != 1 || request.Targets[0].Id != stored.Table.Id)
                throw new ArgumentException(WrongTargetMessage);
            var tables = await Catalog.TablesAsync(session, conn, stored.Table, ct);
            var table = tables.Single();

            // Re-read every name from the catalog: the stored suggestion only says which ones.
            string Resolve(string column) =>
                table.Columns.FirstOrDefault(c => string.Equals(c.Name, column, StringComparison.Ordinal))?.Name
                ?? throw new ArgumentException(TableChangedMessage);
            var keys = stored.Keys.Select(k => new DbaIndexKeyColumn(Resolve(k.Column), k.Desc)).ToList();
            var includes = stored.Includes.Select(Resolve).ToList();
            var filter = stored.Filter is { } f ? new DbaIndexFilter(Resolve(f.Column), true) : null;

            var (statements, inTx) = Create(session, table, stored.IndexName, keys, includes, filter, request.Options, stored.ReadMostly, warnings);
            if (stored.EstSizeBytes > 1L << 30)
                warnings.Add(LargeIndexWarning);
            string? reason = table.Indexes.Any(i => string.Equals(i.Name, stored.IndexName, StringComparison.OrdinalIgnoreCase))
                ? $"An index named {stored.IndexName} already exists on this table."
                : await ObjectPermissionAsync(session, conn, table, ct);
            return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan("create-index", statements, inTx, warnings, reason is null, reason,
                new DbaDdlEstimate(stored.EstSizeBytes, stored.BuildClass), new DbaIndexBuild(table.Ref, stored.IndexName)));
        }

        // drop-index: every target an index ref, resolved through its table.
        var found = new List<(AdvisorTable, AdvisorIndex)>();
        foreach (var target in request.Targets)
        {
            if (target.Kind != DbaNodeKinds.Index)
                throw new ArgumentException("drop-index targets indexes.");
            var table = (await Catalog.TablesAsync(session, conn, target, ct)).Single();
            var index = table.Indexes.FirstOrDefault(i => i.Ref == target) ?? throw AdvisorCatalogs.Gone(target);
            if (index.Primary || index.Clustered || index.BacksConstraint)
                throw new ArgumentException(ConstraintMessage);
            found.Add((table, index));
        }
        var (drops, dropTx) = Drop(session, found, request.Options, warnings);
        string? denied = null;
        foreach (var t in found.Select(f => f.Item1).DistinctBy(t => t.Ref.Id))
            denied ??= await ObjectPermissionAsync(session, conn, t, ct);
        return DbaSection<DbaDdlPlan>.Ok(new DbaDdlPlan("drop-index", drops, dropTx, warnings, denied is null, denied, new DbaDdlEstimate(null, "seconds")));
    }

    /// <summary>"schema"."table" through the dialect (catalog names only).</summary>
    protected static string Qualified(ISqlDialect dialect, AdvisorTable table) =>
        string.IsNullOrEmpty(table.Schema)
            ? dialect.EscapeIdentifier(table.Name)
            : dialect.EscapeIdentifier(table.Schema) + "." + dialect.EscapeIdentifier(table.Name);

    protected static string KeyList(ISqlDialect dialect, IEnumerable<DbaIndexKeyColumn> keys, bool explicitAsc = false) =>
        string.Join(", ", keys.Select(k => dialect.EscapeIdentifier(k.Column) + (k.Desc ? " DESC" : explicitAsc ? " ASC" : "")));

    protected static string NameList(ISqlDialect dialect, IEnumerable<string> names) =>
        string.Join(", ", names.Select(dialect.EscapeIdentifier));
}
