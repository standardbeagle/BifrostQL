using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Dba.DataTools.ViewDiff;

/// <summary>
/// One table as the database holds it beside the same rows as the API serves them (spec G2).
/// <para>The raw side reads the database directly: every column of the raw model's table, a
/// key-ordered window of <c>limit + 1</c> rows (the extra row is the truncation sentinel). It
/// cannot go through the intent pipeline, because the pipeline's soft-delete filter is in the
/// always-on data-integrity band: a raw read through it would never show a deleted row.</para>
/// <para>The API side runs one <see cref="QueryIntent"/> through <see cref="IQueryIntentExecutor"/>
/// under the requested profile, for exactly the raw window's keys, so the two sides cover the
/// same rows and every row the API leaves out is a raw row with a reason. Its SQL is the text
/// the executor ran (<see cref="QueryIntentResult.Sql"/>); both texts are held per request and
/// never logged.</para>
/// </summary>
public sealed class ViewDiffService
{
    private readonly IServiceProvider _services;

    public ViewDiffService(IServiceProvider services) => _services = services;

    public const string NoKeySentence = "This table has no primary key, so its rows cannot be matched between the database and the API.";

    public const string ApiRefusedSentence = "The API refused to read this table.";

    public async Task<DbaSection<DbaViewDiff>> DiffAsync(DbaSession session, IDbModel model, IDbTable table, DbaViewDiffRequest request, CancellationToken ct)
    {
        var keys = table.KeyColumns.ToList();
        if (keys.Count == 0)
            return DbaSection<DbaViewDiff>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.ViewDiff, NoKeySentence));

        var columns = table.Columns.OrderBy(c => c.OrdinalPosition).ToList();
        var rawSql = RawSql(session.Dialect, table, columns, keys, request.Offset, request.Limit + 1);

        // ---- the raw side --------------------------------------------------------------------
        var rawRows = new List<object?[]>();
        var truncated = false;
        await using (var conn = await session.OpenAsync(ct))
        await using (var cmd = session.Command(conn, rawSql))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (rawRows.Count == request.Limit)
                {
                    truncated = true;
                    break;
                }
                var values = new object?[columns.Count];
                for (var i = 0; i < columns.Count; i++)
                    values[i] = reader.IsDBNull(i) ? null : DbCell.Read(reader, i);
                rawRows.Add(values);
            }
        }

        // ---- the API side --------------------------------------------------------------------
        var profileName = string.IsNullOrEmpty(request.Profile) ? null : request.Profile;
        var executor = _services.GetService<IQueryIntentExecutor>();
        IDbModel? apiModel = null;
        IDbTable? apiTable = null;
        string? refusal = null;
        string apiSql = "";
        string apiGraphQl = "";
        IReadOnlyList<IReadOnlyDictionary<string, object?>> apiRows = [];
        if (executor is null)
        {
            refusal = "The API is not running in this window.";
        }
        else
        {
            var userContext = ProfileContext(profileName);
            apiModel = await executor.GetModelAsync(null, userContext);
            apiTable = DataToolsModel.FindTable(apiModel, table.TableSchema, table.DbName);
            if (apiTable is null || DataToolsModel.IsHidden(apiModel, apiTable))
            {
                refusal = "The API does not serve this table.";
                apiTable = null;
            }
            else if (rawRows.Count > 0)
            {
                var query = ApiQuery(apiTable, keys, columns, rawRows);
                apiGraphQl = GraphQlText(apiTable, query, keys, rawRows.Count);
                try
                {
                    var result = await executor.ExecuteAsync(new QueryIntent { Query = query, UserContext = userContext }, ct);
                    apiRows = result.Rows;
                    apiSql = result.Sql;
                }
                catch (BifrostExecutionError ex) when (!ct.IsCancellationRequested)
                {
                    // The pipeline's refusal text is not forwarded (invariant 3): the sentence comes
                    // from the table's own rules.
                    BifrostErrorSink.Handled(nameof(ViewDiffService), "the API side of a view diff was refused; shown as a sentence.", ex);
                    refusal = apiTable.GetMetadataValue(MetadataKeys.Security.TenantFilter) is { Length: > 0 }
                        ? DiffReasoner.TenantRefusalEffect
                        : ApiRefusedSentence;
                }
            }
        }

        // ---- the diff ------------------------------------------------------------------------
        var diffColumns = columns.Select(c =>
        {
            var (api, reason) = refusal is not null && apiTable is null ? (null, DiffReasoner.Hidden) : DiffReasoner.ColumnReason(apiTable, c);
            return new DbaViewDiffColumn(c.DbName, c.DataType, keys.Contains(c), api, reason);
        }).ToList();

        // The API's key columns, to read each served row's key (by DB name, or its GraphQL name).
        var apiKeys = keys.Select(k => (k.DbName, Gql: apiTable is null ? null : DataToolsModel.FindColumn(apiTable, k.DbName)?.GraphQlName)).ToList();
        var apiByKey = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var row in apiRows)
            apiByKey[DataValues.KeyText(apiKeys.Select(k => Get(row, k.DbName, k.Gql)))] = row;

        var keyIndexes = keys.Select(k => columns.IndexOf(k)).ToArray();
        var rows = new List<DbaViewDiffRow>(rawRows.Count);
        foreach (var raw in rawRows)
        {
            var rawByName = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var rawWire = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < columns.Count; i++)
            {
                rawByName[columns[i].DbName] = raw[i];
                rawWire[columns[i].DbName] = DataValues.ToWire(raw[i]);
            }
            var key = DataValues.KeyText(keyIndexes.Select(i => raw[i]));
            if (refusal is null && apiByKey.TryGetValue(key, out var api))
            {
                var apiWire = new Dictionary<string, object?>(StringComparer.Ordinal);
                var diffs = new List<string>();
                foreach (var column in diffColumns.Where(c => c.Api is not null))
                {
                    var apiValue = Get(api, column.Name, column.Api!.GraphQlName);
                    apiWire[column.Name] = DataValues.ToWire(apiValue);
                    if (!DataValues.SameValue(rawByName[column.Name], apiValue))
                        diffs.Add(column.Name);
                }
                rows.Add(new DbaViewDiffRow(key, true, true, null, diffs, rawWire, apiWire));
            }
            else
            {
                var reason = refusal is not null ? null : DiffReasoner.RowReason(apiTable!, rawByName);
                rows.Add(new DbaViewDiffRow(key, true, false, reason, [], rawWire, null));
            }
        }

        var rawGraphQl = $"# The raw side reads the database directly; it has no GraphQL form.\n{rawSql}";
        return DbaSection<DbaViewDiff>.Ok(new DbaViewDiff(
            new DbaTableName(table.TableSchema, table.DbName),
            profileName ?? "default",
            diffColumns,
            rows,
            new DbaViewDiffTexts(rawGraphQl, apiGraphQl),
            new DbaViewDiffTexts(rawSql, apiSql),
            apiModel is null ? [] : DiffReasoner.AppliedRules(apiModel, apiTable ?? DataToolsModel.FindTable(apiModel, table.TableSchema, table.DbName)),
            refusal,
            truncated));
    }

    /// <summary>Unknown profile: a sanitized 400 that does not echo the name.</summary>
    public const string UnknownProfileMessage = "That API profile does not exist.";

    /// <summary>
    /// The user context the API side runs under: the named profile stamped as the GraphQL path
    /// stamps it (so the executor resolves that profile's model and modules), or none for the
    /// endpoint's default. An unregistered name is the caller's error, refused without the name.
    /// </summary>
    private Dictionary<string, object?> ProfileContext(string? name)
    {
        var context = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (name is null) return context;
        var profile = _services.GetService<BifrostProfileRegistry>()?.Get(name)
            ?? throw BifrostErrorSink.LookupMiss(UnknownProfileMessage, "view diff named an API profile the registry does not hold.", nameof(ViewDiffService));
        context[BifrostProfile.UserContextKey] = profile;
        return context;
    }

    /// <summary>A served row's cell, under its DB name or, failing that, its GraphQL name.</summary>
    private static object? Get(IReadOnlyDictionary<string, object?> row, string column, string? graphQlName)
    {
        foreach (var name in graphQlName is null ? new[] { column } : new[] { column, graphQlName })
        {
            if (row.TryGetValue(name, out var v)) return v;
            foreach (var (k, value) in row)
            {
                if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
                    return value;
            }
        }
        return null;
    }

    /// <summary>Every raw column, ordered by the key, one window. Pure, for the golden tests.</summary>
    public static string RawSql(ISqlDialect dialect, IDbTable table, IReadOnlyList<ColumnDto> columns, IReadOnlyList<ColumnDto> keys, int offset, int window)
    {
        var sql = new StringBuilder("SELECT ");
        sql.Append(string.Join(", ", columns.Select(c => dialect.EscapeIdentifier(c.DbName))));
        sql.Append(" FROM ").Append(dialect.TableReference(table.TableSchema, table.DbName));
        sql.Append(dialect.Pagination(keys.Select(k => dialect.EscapeIdentifier(k.DbName)), offset, window));
        return sql.ToString();
    }

    /// <summary>
    /// The API read for the raw window's keys: every served column of the API table, ordered by
    /// key, filtered to the window's keys (an <c>_in</c> on a single key, an OR of per-row ANDs
    /// on a composite one: every key column, never the first alone).
    /// </summary>
    internal static GqlObjectQuery ApiQuery(IDbTable apiTable, IReadOnlyList<ColumnDto> rawKeys, IReadOnlyList<ColumnDto> rawColumns, IReadOnlyList<object?[]> rawRows)
    {
        var apiKeys = rawKeys.Select(k => DataToolsModel.FindColumn(apiTable, k.DbName)
            ?? throw new BifrostExecutionError("The API table's key differs from the database's.")).ToList();
        var keyIndexes = rawKeys.Select(k => rawColumns.ToList().IndexOf(k)).ToArray();

        object filter;
        if (apiKeys.Count == 1)
        {
            filter = new Dictionary<string, object?>
            {
                [apiKeys.Single().GraphQlName] = new Dictionary<string, object?> { ["_in"] = rawRows.Select(r => r[keyIndexes.Single()]).ToList() },
            };
        }
        else
        {
            filter = new Dictionary<string, object?>
            {
                ["or"] = rawRows.Select(r => (object?)new Dictionary<string, object?>
                {
                    ["and"] = apiKeys.Select((k, i) => (object?)new Dictionary<string, object?>
                    {
                        [k.GraphQlName] = new Dictionary<string, object?> { ["_eq"] = r[keyIndexes[i]] },
                    }).ToList(),
                }).ToList(),
            };
        }

        var query = new GqlObjectQuery
        {
            DbTable = apiTable,
            SchemaName = apiTable.TableSchema,
            TableName = apiTable.DbName,
            GraphQlName = apiTable.GraphQlName,
            Path = apiTable.GraphQlName,
            Filter = TableFilter.FromObject(filter, apiTable),
            Sort = apiKeys.Select(k => $"{k.GraphQlName}_asc").ToList(),
            Limit = rawRows.Count,
        };
        foreach (var column in apiTable.Columns.OrderBy(c => c.OrdinalPosition).Where(c => !DataToolsModel.IsHidden(c)))
            query.ScalarColumns.Add(new GqlObjectColumn(column.DbName));
        return query;
    }

    /// <summary>The GraphQL request the API read is equivalent to, with the window's keys as a variable.</summary>
    internal static string GraphQlText(IDbTable apiTable, GqlObjectQuery query, IReadOnlyList<ColumnDto> keys, int count)
    {
        var fields = apiTable.Columns.OrderBy(c => c.OrdinalPosition).Where(c => !DataToolsModel.IsHidden(c)).Select(c => c.GraphQlName);
        var sort = string.Join(", ", query.Sort);
        var filter = keys.Count == 1
            ? $"{{ {keys.Single().GraphQlName}: {{ _in: $keys }} }}"
            : "{ or: $keys }";
        return $"query ViewDiff($keys: [...]) {{\n  {apiTable.GraphQlName}(filter: {filter}, sort: [{sort}], limit: {count}) {{\n    data {{ {string.Join(" ", fields)} }}\n  }}\n}}";
    }
}
