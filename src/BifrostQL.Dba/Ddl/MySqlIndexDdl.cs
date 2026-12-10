using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.MySql;

namespace BifrostQL.Dba.Ddl;

/// <summary>
/// MySQL create/drop index (spec 2f): <c>ALTER TABLE `s`.`t` ADD INDEX `ix` (`a`, `b` DESC, `c`),
/// ALGORITHM=INPLACE, LOCK=NONE</c>. MySQL has no INCLUDE: a covering index is an extended key, the
/// covered columns trailing the key, and InnoDB adds the primary key to every secondary, so those
/// columns are never listed (the advisor drops them; TEXT/BLOB never reach here). INPLACE with
/// LOCK=NONE keeps the table readable and writable, and MySQL refuses the statement instead of
/// locking when it cannot. MySQL DDL commits implicitly, so nothing runs in a transaction.
/// </summary>
public sealed class MySqlIndexDdl : IndexDdlBase
{
    public const string OnlineWarning = "ALGORITHM=INPLACE, LOCK=NONE keeps the table readable and writable; MySQL refuses the statement rather than lock the table if it cannot.";

    protected override IAdvisorCatalog Catalog { get; } = new MySqlAdvisorCatalog();

    protected override (IReadOnlyList<string>, bool) Create(DbaSession session, AdvisorTable table, string name, IReadOnlyList<DbaIndexKeyColumn> keys,
        IReadOnlyList<string> includes, DbaIndexFilter? filter, DbaDdlOptions options, bool readMostly, List<string> warnings)
    {
        warnings.Add(OnlineWarning);
        if (includes.Count > 0)
            warnings.Add("MySQL has no INCLUDE: the covered columns follow the key columns, and the primary key rides along in every entry.");
        if (filter is not null)
            warnings.Add("MySQL has no partial indexes: the index covers every row.");
        var columns = keys.Concat(includes.Select(c => new DbaIndexKeyColumn(c, false)))
            .Where(k => !table.ImplicitColumns.Contains(k.Column) || keys.Contains(k))
            .ToList();
        var bytes = columns.Sum(k => table.Column(k.Column)?.MaxBytes ?? 0);
        var rules = IndexEngineRules.For(session.Engine);
        if (bytes > rules.MaxKeyBytes || columns.Count > rules.MaxKeyColumns)
            warnings.Add($"The index is {bytes} bytes over {columns.Count} columns; InnoDB allows {rules.MaxKeyBytes} bytes and {rules.MaxKeyColumns} columns, so MySQL may refuse it.");
        return ([RenderCreate(MySqlDialect.Instance, table.Schema, table.Name, name, columns)], false);
    }

    public static string RenderCreate(ISqlDialect d, string schema, string table, string name, IReadOnlyList<DbaIndexKeyColumn> columns) =>
        $"ALTER TABLE {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)} ADD INDEX {d.EscapeIdentifier(name)} ({KeyList(d, columns)}), ALGORITHM=INPLACE, LOCK=NONE";

    public static string RenderDrop(ISqlDialect d, string schema, string table, string name) =>
        $"ALTER TABLE {d.EscapeIdentifier(schema)}.{d.EscapeIdentifier(table)} DROP INDEX {d.EscapeIdentifier(name)}, ALGORITHM=INPLACE, LOCK=NONE";

    protected override (IReadOnlyList<string>, bool) Drop(DbaSession session, IReadOnlyList<(AdvisorTable Table, AdvisorIndex Index)> indexes, DbaDdlOptions options, List<string> warnings) =>
        (indexes.Select(x => RenderDrop(MySqlDialect.Instance, x.Table.Schema, x.Table.Name, x.Index.Name)).ToList(), false);
}
