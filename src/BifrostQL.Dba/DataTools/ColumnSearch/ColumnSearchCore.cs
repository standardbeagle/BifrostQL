using System.Data.Common;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.DataTools.ColumnSearch;

/// <summary>
/// Column search shared by the four engines (spec G1). Each engine supplies only its catalog
/// SELECT (constant text) and the expressions for the column name, type name and schema; the
/// term, the scope schema and every type name travel as parameters. The window is
/// <c>limit + 1</c> rows ordered by schema, table and column position, so the extra row is the
/// <c>truncated</c> sentinel.
/// <para>The whole-database search reads its <c>column:</c> slice through the same SELECT
/// (<see cref="ReadInventoryAsync"/>): one catalog query and one <see cref="Enrich"/> per engine,
/// with the name match applied by the search's matcher instead of in SQL.</para>
/// </summary>
public abstract class ColumnSearchCore : IDbaColumnSearch
{
    /// <summary>The catalog SELECT with no WHERE: columns schema, table, column, type, nullable, is_pk, is_view, comment.</summary>
    protected abstract string Select { get; }

    /// <summary>Conditions every row of <see cref="Select"/> must meet (user objects only), or null.</summary>
    protected abstract string? BaseWhere { get; }

    protected abstract string NameExpr { get; }

    protected abstract string TypeExpr { get; }

    protected abstract string SchemaExpr { get; }

    /// <summary>The ORDER BY expressions (schema, table, column position).</summary>
    protected abstract IReadOnlyList<string> OrderBy { get; }

    /// <summary>
    /// True when the families are applied after the read (SQLite's free-form declared types);
    /// the read then takes up to <see cref="ClientFilterCeiling"/> rows.
    /// </summary>
    protected virtual bool FamiliesAfterRead => false;

    /// <summary>The most rows a client-filtered read takes before families and the limit apply.</summary>
    public const int ClientFilterCeiling = 20_000;

    public async Task<DbaSection<DbaColumnSearchResult>> SearchAsync(DbaSession session, IDbModel model, DbaColumnSearchRequest request, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, "");
        cmd.CommandText = BuildSql(session, request, cmd);

        var hits = new List<DbaColumnHit>();
        var truncated = false;
        var read = 0;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                read++;
                var hit = Enrich(session.Engine, model,
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3),
                    ReadBool(reader, 4), ReadBool(reader, 5), ReadBool(reader, 6));
                if (FamiliesAfterRead && request.TypeFamilies.Count > 0 && !request.TypeFamilies.Contains(hit.Family))
                    continue;
                if (!request.IncludeHidden && hit.HiddenInApi)
                    continue;
                if (hits.Count == request.Limit)
                {
                    truncated = true;
                    break;
                }
                hits.Add(hit);
            }
        }
        // Rows dropped after the read (hidden columns, SQLite's families) can leave fewer hits
        // than the limit while the statement's own window was full: more matches exist.
        if (!truncated && read >= SqlWindow(request))
            truncated = true;
        return DbaSection<DbaColumnSearchResult>.Ok(new DbaColumnSearchResult(hits, truncated));
    }

    /// <summary>The rows the statement reads: the limit plus the truncation sentinel, or the ceiling when filtering after the read.</summary>
    private int SqlWindow(DbaColumnSearchRequest request) => FamiliesAfterRead ? ClientFilterCeiling : request.Limit + 1;

    /// <summary>The statement text; adds its parameters to <paramref name="cmd"/>. Pure, for the golden tests.</summary>
    public string BuildSql(DbaSession session, DbaColumnSearchRequest request, DbCommand cmd) =>
        BuildSql(session.Engine, session.Dialect, request, (name, value) => DbaSession.Param(cmd, name, value));

    public string BuildSql(BifrostDbProvider engine, Core.QueryModel.ISqlDialect dialect, DbaColumnSearchRequest request, Action<string, object?> param)
    {
        var where = new List<string>();
        if (BaseWhere is { } baseWhere)
            where.Add(baseWhere);

        var term = StringNormalizer.Normalize(request.Term);
        if (request.Match == "exact")
        {
            where.Add($"LOWER({NameExpr}) = @term");
            param("@term", term);
        }
        else
        {
            var escaped = dialect.EscapeLikeValue(term);
            where.Add($"LOWER({NameExpr}) LIKE @term{dialect.LikeEscapeClause}");
            param("@term", request.Match == "prefix" ? escaped + "%" : "%" + escaped + "%");
        }

        if (request.Schema is { } schema)
        {
            where.Add($"{SchemaExpr} = @schema");
            param("@schema", schema);
        }

        if (!FamiliesAfterRead && request.TypeFamilies.Count > 0)
            where.Add(FamilyPredicate(engine, request.TypeFamilies, param));

        return Compose(dialect, where, SqlWindow(request));
    }

    private string Compose(Core.QueryModel.ISqlDialect dialect, IReadOnlyList<string> where, int limit)
    {
        var sql = new StringBuilder(Select);
        if (where.Count > 0)
            sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        sql.Append(dialect.Pagination(OrderBy, 0, limit));
        return sql.ToString();
    }

    /// <summary>Every user column of the database (no name predicate), <paramref name="ceiling"/> + 1 rows at most. Pure, for the golden tests.</summary>
    public string BuildInventorySql(Core.QueryModel.ISqlDialect dialect, int ceiling) =>
        Compose(dialect, BaseWhere is { } baseWhere ? [baseWhere] : [], ceiling + 1);

    /// <summary>
    /// Every user column with what the model says about it and its catalog comment, for the
    /// whole-database search. <c>Truncated</c>: the catalog holds more than <paramref name="ceiling"/>.
    /// </summary>
    public async Task<(IReadOnlyList<(DbaColumnHit Hit, string? Comment)> Columns, bool Truncated)> ReadInventoryAsync(
        DbaSession session, IDbModel model, int ceiling, CancellationToken ct)
    {
        await using var conn = await session.OpenAsync(ct);
        await using var cmd = session.Command(conn, BuildInventorySql(session.Dialect, ceiling));
        var columns = new List<(DbaColumnHit, string?)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (columns.Count == ceiling)
                return (columns, true);
            var hit = Enrich(session.Engine, model,
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3),
                ReadBool(reader, 4), ReadBool(reader, 5), ReadBool(reader, 6));
            columns.Add((hit, reader.IsDBNull(7) ? null : Convert.ToString(reader.GetValue(7), System.Globalization.CultureInfo.InvariantCulture)));
        }
        return (columns, false);
    }

    /// <summary><c>LOWER(type) IN (@t0, …)</c> for the named families; <c>other</c> adds "none of the known names".</summary>
    private string FamilyPredicate(BifrostDbProvider engine, IReadOnlySet<string> families, Action<string, object?> param)
    {
        var parts = new List<string>();
        var index = 0;
        string List(IEnumerable<string> names)
        {
            var refs = new List<string>();
            foreach (var name in names)
            {
                var p = $"@t{index++}";
                param(p, name);
                refs.Add(p);
            }
            return string.Join(", ", refs);
        }

        var wanted = families.Where(f => f != TypeFamilies.Other).SelectMany(f => TypeFamilies.NamesOf(engine, f)).Distinct().ToList();
        if (wanted.Count > 0)
            parts.Add($"LOWER({TypeExpr}) IN ({List(wanted)})");
        if (families.Contains(TypeFamilies.Other))
            parts.Add($"LOWER({TypeExpr}) NOT IN ({List(TypeFamilies.AllNames(engine))})");
        // A family with no type on this engine (uuid on MySQL) matches nothing.
        return parts.Count == 0 ? "1 = 0" : "(" + string.Join(" OR ", parts) + ")";
    }

    internal static DbaColumnHit Enrich(BifrostDbProvider engine, IDbModel model, string schema, string tableName, string columnName,
        string typeName, bool nullable, bool isPk, bool isView)
    {
        var family = TypeFamilies.FamilyOf(engine, typeName);
        var table = DataToolsModel.FindTable(model, schema, tableName);
        if (table is null)
            return new DbaColumnHit(schema, tableName, columnName, typeName, family, nullable, isPk, null, false, true, null, null, isView);

        var tableHidden = DataToolsModel.IsHidden(model, table);
        var column = DataToolsModel.FindColumn(table, columnName);
        DbaColumnRef? fk = null;
        if (column is not null && DataToolsModel.LinkTarget(table, column) is var (parent, parentColumn))
            fk = new DbaColumnRef(parent.TableSchema, parent.DbName, parentColumn.DbName);
        return new DbaColumnHit(
            schema, tableName, columnName, typeName, family, nullable, isPk, fk,
            InModel: true,
            HiddenInApi: tableHidden || column is null || DataToolsModel.IsHidden(column),
            Label: column is null ? null : DataToolsModel.Label(column),
            GraphQlTable: tableHidden ? null : table.GraphQlName,
            IsView: isView);
    }

    private static bool ReadBool(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return false;
        return reader.GetValue(ordinal) switch
        {
            bool b => b,
            string s => s is "1" or "true" or "YES",
            var v => Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture) != 0,
        };
    }
}
