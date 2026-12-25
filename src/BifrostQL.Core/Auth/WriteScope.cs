using System.Collections;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

/// <summary>
/// One parsed <c>policy-write-scope</c> term, before it is resolved against the model:
/// <c>column = {key}</c> (<see cref="MemberTable"/> null) or
/// <c>column in schema.table(member_col: filter_col = {key}[, flag_col])</c>.
/// </summary>
internal sealed record WriteScopeTerm(
    string Column,
    string ContextKey,
    string? MemberTable = null,
    string? MemberColumn = null,
    string? FilterColumn = null,
    string? FlagColumn = null);

/// <summary>
/// A term resolved against the model: every name is a column or table the model has, so the
/// SQL renders identifiers from the model through the dialect, never from the metadata text.
/// </summary>
internal sealed record ResolvedWriteScopeTerm(
    ColumnDto Column,
    string ContextKey,
    IDbTable? MemberTable,
    ColumnDto? MemberColumn,
    ColumnDto? FilterColumn,
    ColumnDto? FlagColumn);

/// <summary>
/// The <c>policy-write-scope</c> grammar, its resolution against the model, and the SQL it
/// compiles to. The one parser: the model-load validator and the write path both call
/// <see cref="Parse"/> and <see cref="Resolve"/>.
/// </summary>
internal static class WriteScope
{
    /// <summary>The refusal every out-of-scope write gets. Names no table, column or key.</summary>
    public const string DeniedMessage = "The write is outside the caller's write scope.";

    /// <summary>
    /// The sentence a write refused for being outside the row scope of <paramref name="table"/>
    /// answers: the table's <c>write-scope-message</c>, else <paramref name="fallback"/> (the
    /// refusing guard's own sentence). The one reader of the key: the <c>auto-filter</c> write guard
    /// and the write scope both ask it.
    /// </summary>
    public static string RefusalFor(IDbTable table, string fallback)
    {
        var message = table.GetMetadataValue(MetadataKeys.Policy.WriteScopeMessage)?.Trim();
        return string.IsNullOrEmpty(message) ? fallback : message;
    }

    /// <summary>The refusal for a write-scope key the caller's user context does not hold.</summary>
    public const string MissingContextMessage =
        "Write-scope authorization context is required but was not provided.";

    private const string Ident = "[A-Za-z_][A-Za-z0-9_]*";
    private const string Key = @"\{\s*(?<key>[^{}\s]+)\s*\}";

    // Config text, parsed at model load and per write: anchored, no nested quantifiers.
    private static readonly Regex EqTerm = new(
        $@"^\s*(?<col>{Ident})\s*=\s*{Key}\s*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

    private static readonly Regex InTerm = new(
        $@"^\s*(?<col>{Ident})\s+[iI][nN]\s+(?<table>{Ident}(?:\.{Ident})?)\s*\(\s*(?<member>{Ident})\s*:\s*(?<filter>{Ident})\s*=\s*{Key}\s*(?:,\s*(?<flag>{Ident})\s*)?\)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, Regex.InfiniteMatchTimeout);

    /// <summary>Whether <paramref name="table"/> declares a write scope (the hook gate).</summary>
    public static bool AppliesTo(IDbTable table)
        => !string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Policy.WriteScope));

    /// <summary>
    /// The table's exempt grants: <c>policy-write-scope-exempt</c>, split like every other
    /// grant list.
    /// </summary>
    public static IReadOnlySet<string> ExemptGrants(IDbTable table)
        => new HashSet<string>(
            PolicyConfigCollector.SplitList(table.GetMetadataValue(MetadataKeys.Policy.WriteScopeExempt)),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the write scope binds this caller on <paramref name="table"/>: the table declares
    /// one and the caller is neither the engine, the model admin role nor a holder of an exempt
    /// grant. Grants are the roles and permissions <see cref="PolicyIdentity"/> reads, the same set
    /// the policy grants and <c>policy-row-scope-exempt</c> are judged on.
    /// </summary>
    public static bool Binds(IDbTable table, IDictionary<string, object?> userContext)
    {
        if (!AppliesTo(table))
            return false;
        var identity = PolicyIdentity.FromUserContext(userContext);
        if (new PolicyEvaluator().IsAdmin(PolicyConfigCollector.AdminRoleOf(table), identity))
            return false;
        var exempt = ExemptGrants(table);
        return !identity.Grants.Any(exempt.Contains);
    }

    /// <summary>
    /// Splits a <c>policy-write-scope</c> value into its terms. Throws
    /// <see cref="InvalidOperationException"/> naming the bad term on any deviation.
    /// </summary>
    public static IReadOnlyList<WriteScopeTerm> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("policy-write-scope must contain at least one term.");

        var terms = new List<WriteScopeTerm>();
        foreach (var part in raw.Split('|'))
        {
            var text = part.Trim();
            if (text.Length == 0)
                throw new InvalidOperationException(
                    "policy-write-scope has an empty term; terms are joined by a single '|'.");

            var eq = EqTerm.Match(text);
            if (eq.Success)
            {
                terms.Add(new WriteScopeTerm(eq.Groups["col"].Value, eq.Groups["key"].Value));
                continue;
            }

            var inTerm = InTerm.Match(text);
            if (inTerm.Success)
            {
                terms.Add(new WriteScopeTerm(
                    inTerm.Groups["col"].Value,
                    inTerm.Groups["key"].Value,
                    inTerm.Groups["table"].Value,
                    inTerm.Groups["member"].Value,
                    inTerm.Groups["filter"].Value,
                    inTerm.Groups["flag"].Success ? inTerm.Groups["flag"].Value : null));
                continue;
            }

            throw new InvalidOperationException(
                $"policy-write-scope term '{text}' must be 'column = {{key}}' or " +
                "'column in schema.table(member_col: filter_col = {key}[, flag_col])'.");
        }
        return terms;
    }

    /// <summary>
    /// Parses <paramref name="table"/>'s write scope and resolves every name against
    /// <paramref name="model"/>: the scoped column on the table, the membership table by its
    /// schema-qualified (or unique bare) name, and its member, filter and flag columns. The flag
    /// column must be boolean. Throws <see cref="InvalidOperationException"/> naming the miss.
    /// </summary>
    public static IReadOnlyList<ResolvedWriteScopeTerm> Resolve(IDbModel model, IDbTable table)
    {
        var resolved = new List<ResolvedWriteScopeTerm>();
        foreach (var term in Parse(table.GetMetadataValue(MetadataKeys.Policy.WriteScope)))
        {
            var column = ColumnOf(table, term.Column)
                ?? throw new InvalidOperationException(
                    $"policy-write-scope column '{term.Column}' does not exist on the table.");
            if (term.MemberTable is null)
            {
                resolved.Add(new ResolvedWriteScopeTerm(column, term.ContextKey, null, null, null, null));
                continue;
            }

            if (!model.TryGetTableFromClientName(term.MemberTable, out var member))
                throw new InvalidOperationException(
                    $"policy-write-scope membership table '{term.MemberTable}' does not exist or is ambiguous; " +
                    "name it as schema.table.");
            var memberColumn = ColumnOf(member, term.MemberColumn!)
                ?? throw new InvalidOperationException(
                    $"policy-write-scope column '{term.MemberColumn}' does not exist on '{term.MemberTable}'.");
            var filterColumn = ColumnOf(member, term.FilterColumn!)
                ?? throw new InvalidOperationException(
                    $"policy-write-scope column '{term.FilterColumn}' does not exist on '{term.MemberTable}'.");
            ColumnDto? flagColumn = null;
            if (term.FlagColumn is not null)
            {
                flagColumn = ColumnOf(member, term.FlagColumn)
                    ?? throw new InvalidOperationException(
                        $"policy-write-scope flag column '{term.FlagColumn}' does not exist on '{term.MemberTable}'.");
                if (!string.Equals(model.TypeMapper.GetGraphQlType(flagColumn.EffectiveDataType), "Boolean", StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"policy-write-scope flag column '{term.FlagColumn}' on '{term.MemberTable}' must be boolean " +
                        $"(it is '{flagColumn.DataType}').");
            }
            resolved.Add(new ResolvedWriteScopeTerm(column, term.ContextKey, member, memberColumn, filterColumn, flagColumn));
        }
        return resolved;
    }

    /// <summary>The user-context keys the table's write scope reads (none when it cannot parse).</summary>
    public static IEnumerable<string> ContextKeys(IDbTable table)
    {
        if (!AppliesTo(table))
            return Array.Empty<string>();
        try
        {
            return Parse(table.GetMetadataValue(MetadataKeys.Policy.WriteScope)).Select(t => t.ContextKey).ToArray();
        }
        catch (InvalidOperationException)
        {
            // Model load refuses such a table; there is no key to protect.
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Whether <paramref name="table"/>'s write scope reads <paramref name="other"/> as a
    /// membership table, so rows of <paramref name="other"/> must be written first. A table that
    /// reads itself needs no order.
    /// </summary>
    public static bool ReadsMembershipFrom(IDbTable table, IDbTable other)
    {
        if (!AppliesTo(table) || ReferenceEquals(table, other))
            return false;
        try
        {
            return Parse(table.GetMetadataValue(MetadataKeys.Policy.WriteScope)).Any(term =>
                string.Equals(term.MemberTable, other.DbName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(term.MemberTable, $"{other.TableSchema}.{other.DbName}", StringComparison.OrdinalIgnoreCase));
        }
        catch (InvalidOperationException)
        {
            // Model load refuses such a table, and the write scope itself refuses the write.
            return false;
        }
    }

    private static ColumnDto? ColumnOf(IDbTable table, string name)
        => table.ColumnLookup.TryGetValue(name, out var column) ? column : null;

    /// <summary>
    /// The caller's values for every term's key, coerced to the column each is compared with
    /// (the scoped column for <c>column = {key}</c>, the filter column for a membership term). A
    /// scalar key is one value; an array key is its elements, possibly none. Fail-closed: a
    /// missing or null key, a null element or a value the column cannot hold throws
    /// <c>ACCESS_DENIED</c> with a message that names nothing.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<object>> ContextValues(
        IDbModel model, IDbTable table, IReadOnlyList<ResolvedWriteScopeTerm> terms, IDictionary<string, object?> userContext)
    {
        var all = new List<IReadOnlyList<object>>(terms.Count);
        foreach (var term in terms)
        {
            if (!userContext.TryGetValue(term.ContextKey, out var raw) || raw is null)
                throw Denied(MissingContextMessage);
            var target = term.MemberTable ?? table;
            var column = term.FilterColumn ?? term.Column;
            var items = raw is IEnumerable enumerable and not string
                ? enumerable.Cast<object?>().ToList()
                : new List<object?> { raw };
            var values = new List<object>(items.Count);
            foreach (var item in items)
            {
                if (item is null)
                    throw Denied(MissingContextMessage);
                values.Add(ContextValueCoercer.Coerce(model.TypeMapper, target, column.ColumnName, item));
            }
            all.Add(values);
        }
        return all;
    }

    /// <summary>How a term reads one of the scoped table's columns.</summary>
    public delegate string ColumnReader(ColumnDto column, ISqlDialect dialect, SqlParameterCollection parameters);

    /// <summary>The stored row's column: its unqualified, dialect-escaped name.</summary>
    public static readonly ColumnReader StoredRow = StoredRowOf(null);

    /// <summary>
    /// The stored row's column, qualified by <paramref name="tableAlias"/> when the statement
    /// reads the scoped table under an alias (a joined read's <c>b</c>).
    /// </summary>
    public static ColumnReader StoredRowOf(string? tableAlias)
        => (column, dialect, _) => string.IsNullOrEmpty(tableAlias)
            ? dialect.EscapeIdentifier(column.DbName)
            : $"{dialect.EscapeIdentifier(tableAlias)}.{dialect.EscapeIdentifier(column.DbName)}";

    /// <summary>
    /// The row as an update leaves it: a column the update sets reads the bound value (a SQL
    /// <c>NULL</c> for null); any other column reads the stored row. An insert is judged on its
    /// stored row after the statement instead (<see cref="WriteScopeGuard.InsertedRowCheck"/>).
    /// </summary>
    public static ColumnReader NewRow(IReadOnlyDictionary<string, object?> data)
        => (column, dialect, parameters) =>
        {
            if (TryGetValue(data, column.DbName, out var value))
            {
                if (value is null)
                    return "NULL";
                var param = parameters.AddParameter(value);
                return DbParameterBinder.ComparisonPlaceholder(dialect, param.Name, column.ParameterDataType, value);
            }
            return dialect.EscapeIdentifier(column.DbName);
        };

    /// <summary>
    /// A row an insert proposes, before it exists: a column <paramref name="data"/> names reads the
    /// bound value (a SQL <c>NULL</c> for null), and any other column reads <c>NULL</c>, so a term
    /// over a column the values leave out matches nothing. <c>_canCreate</c> judges an insert over
    /// it; the insert itself is judged on its stored row (<see cref="WriteScopeGuard.InsertedRowCheck"/>).
    /// </summary>
    public static ColumnReader ProposedRow(IReadOnlyDictionary<string, object?> data)
        => (column, dialect, parameters) =>
        {
            if (!TryGetValue(data, column.DbName, out var value) || value is null)
                return "NULL";
            var param = parameters.AddParameter(value);
            return DbParameterBinder.ComparisonPlaceholder(dialect, param.Name, column.ParameterDataType, value);
        };

    /// <summary>
    /// The row as an update applied from a staging table leaves it: a column in
    /// <paramref name="setColumns"/> reads the staged value, so every row of the run shares one
    /// condition; any other column reads the stored row.
    /// </summary>
    public static ColumnReader StagedRow(IReadOnlyCollection<string> setColumns)
        => (column, dialect, _) => setColumns.Contains(column.DbName, StringComparer.OrdinalIgnoreCase)
            ? $"s.{dialect.EscapeIdentifier(Resolvers.BulkBatch.StagedBulkBatchExecutorBase.StagedColumn(column.DbName))}"
            : dialect.EscapeIdentifier(column.DbName);

    private static bool TryGetValue(IReadOnlyDictionary<string, object?> data, string column, out object? value)
    {
        foreach (var (key, v) in data)
        {
            if (string.Equals(key, column, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }
        value = null;
        return false;
    }

    /// <summary>
    /// Renders the scope as one boolean SQL expression: the terms ORed, each over the row
    /// <paramref name="read"/> describes. Every value is a bound parameter; every identifier comes
    /// from the model through <paramref name="dialect"/>. A membership term is an IN over an
    /// aliased subquery of the membership table, so a column of the same name on both tables
    /// cannot bind to the wrong one. A key with no values makes its term <c>1 = 0</c>.
    /// </summary>
    public static string Render(
        IReadOnlyList<ResolvedWriteScopeTerm> terms,
        IReadOnlyList<IReadOnlyList<object>> values,
        ColumnReader read,
        ISqlDialect dialect,
        SqlParameterCollection parameters)
    {
        var sql = new StringBuilder();
        for (var i = 0; i < terms.Count; i++)
        {
            if (i > 0)
                sql.Append(" OR ");
            sql.Append('(').Append(RenderTerm(terms[i], values[i], read, dialect, parameters, i)).Append(')');
        }
        return sql.ToString();
    }

    private static string RenderTerm(
        ResolvedWriteScopeTerm term, IReadOnlyList<object> values, ColumnReader read,
        ISqlDialect dialect, SqlParameterCollection parameters, int index)
    {
        if (values.Count == 0)
            return "1 = 0";

        var target = read(term.Column, dialect, parameters);
        if (term.MemberTable is null)
            return $"{target} {Compare(term.Column, values, dialect, parameters)}";

        var alias = dialect.EscapeIdentifier($"bws{index}");
        var memberRef = dialect.TableReference(term.MemberTable.TableSchema, term.MemberTable.DbName);
        var sub = new StringBuilder()
            .Append("SELECT ").Append(alias).Append('.').Append(dialect.EscapeIdentifier(term.MemberColumn!.DbName))
            .Append(" FROM ").Append(memberRef).Append(' ').Append(alias)
            .Append(" WHERE ").Append(alias).Append('.').Append(dialect.EscapeIdentifier(term.FilterColumn!.DbName))
            .Append(' ').Append(Compare(term.FilterColumn, values, dialect, parameters));
        if (term.FlagColumn is not null)
        {
            var flag = parameters.AddParameter(true);
            sub.Append(" AND ").Append(alias).Append('.').Append(dialect.EscapeIdentifier(term.FlagColumn.DbName))
                .Append(" = ").Append(DbParameterBinder.ComparisonPlaceholder(dialect, flag.Name, term.FlagColumn.ParameterDataType, true));
        }
        return $"{target} IN ({sub})";
    }

    private static string Compare(ColumnDto column, IReadOnlyList<object> values, ISqlDialect dialect, SqlParameterCollection parameters)
    {
        var placeholders = values.Select(v =>
        {
            var p = parameters.AddParameter(v);
            return DbParameterBinder.ComparisonPlaceholder(dialect, p.Name, column.ParameterDataType, v);
        }).ToList();
        return placeholders.Count == 1 ? $"= {placeholders[0]}" : $"IN ({string.Join(", ", placeholders)})";
    }

    private static BifrostExecutionError Denied(string message)
        => new(message) { ErrorCode = BifrostExecutionError.AccessDeniedCode };
}
