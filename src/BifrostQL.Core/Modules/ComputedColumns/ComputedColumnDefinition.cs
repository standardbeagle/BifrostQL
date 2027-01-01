using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.ComputedColumns;

public enum ComputedColumnKind
{
    /// <summary>
    /// DEPRECATED raw-SQL computed column. The author string is emitted VERBATIM into SQL
    /// (only <c>{column}</c> placeholders are substituted) and is guarded solely by a lexical
    /// token blocklist — the one real injection surface on this feature, and non-portable
    /// across dialects. Prefer <see cref="Expression"/>, whose <see cref="SqlExpr"/> tree has
    /// NO verbatim-SQL path (every literal binds as a parameter, every column is validated).
    /// This kind is admin-gated: <see cref="ComputedColumnConfigCollector"/> rejects a table
    /// carrying it unless the model enables raw SQL (<c>raw-sql: enabled</c>).
    /// </summary>
    [Obsolete(ComputedColumnDefinition.RawSqlDeprecationMessage, error: false)]
    Sql,
    Provider,

    /// <summary>
    /// Structured expression computed column carrying an immutable <see cref="SqlExpr"/> tree,
    /// lowered per dialect via <see cref="ISqlDialect.LowerExpression"/>. The security
    /// boundary is parameterization + schema-validated identifiers, NOT a lexical blocklist:
    /// there is no path by which author-supplied text reaches the SQL string unparameterized.
    /// Replaces the deprecated raw-SQL <see cref="Sql"/> kind.
    /// </summary>
    Expression,
}

public sealed record ComputedColumnDefinition(
    string Name,
    string GraphQlType,
    ComputedColumnKind Kind,
    string ExpressionOrProvider,
    IReadOnlyList<string> Dependencies,
    IReadOnlyDictionary<string, string>? Options = null)
{
    /// <summary>
    /// Deprecation notice shared by the raw-SQL <see cref="ComputedColumnKind.Sql"/> enum member
    /// and <see cref="RenderSqlExpression"/>, so the runtime <c>[Obsolete]</c> warning matches the
    /// XML-doc deprecation wording. Points authors at the structured
    /// <see cref="ComputedColumnKind.Expression"/> kind, which has no verbatim-SQL path.
    /// </summary>
    internal const string RawSqlDeprecationMessage =
        "Raw-SQL computed columns (ComputedColumnKind.Sql / RenderSqlExpression) are deprecated and " +
        "admin-gated; migrate to ComputedColumnKind.Expression (computed-expr), which parameterizes " +
        "every value and has no verbatim-SQL path.";

    private static readonly Regex PlaceholderPattern = new(@"\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);
    private static readonly Regex GraphQlNamePattern = new(@"^[_A-Za-z][_0-9A-Za-z]*$", RegexOptions.Compiled);

    public static bool IsValidGraphQlName(string value) => GraphQlNamePattern.IsMatch(value);

    /// <summary>
    /// The structured expression tree for a <see cref="ComputedColumnKind.Expression"/>
    /// column. Null for the other kinds. Lowered to parameterized, dialect-specific SQL by
    /// <see cref="RenderExpression"/>.
    /// </summary>
    public SqlExpr? Expression { get; init; }

    /// <summary>
    /// Lowers this <see cref="ComputedColumnKind.Expression"/> column to PARAMETERIZED,
    /// dialect-specific SQL. Every <see cref="SqlExpr.Col"/> in the tree is first resolved
    /// through <see cref="ResolveDependencyColumn"/> (the SAME GraphQlLookup-then-ColumnLookup
    /// authority the raw kind uses) so an unknown dependency fails fast with the identical
    /// error shape; every literal/parameter binds into <paramref name="parameters"/> rather
    /// than being interpolated. Unlike <see cref="RenderSqlExpression"/> there is no
    /// verbatim-SQL path and no lexical blocklist — the trust boundary is the lowering itself.
    /// </summary>
    public string RenderExpression(IDbTable table, ISqlDialect dialect, SqlParameterCollection parameters, string? tableAlias = null)
    {
        if (Kind != ComputedColumnKind.Expression)
            throw new InvalidOperationException("Only Expression computed columns can render expression SQL.");
        if (Expression is null)
            throw new BifrostExecutionError($"Computed expression column '{Name}' has no expression tree.");

        var resolved = ResolveColumns(Expression, table);
        return dialect.LowerExpression(resolved, table, parameters, tableAlias);
    }

    /// <summary>
    /// Rewrites every <see cref="SqlExpr.Col"/> name through <see cref="ResolveDependencyColumn"/>
    /// so the tree carries DB column names before lowering. This keeps a SINGLE
    /// column-resolution authority: a dependency may be named by GraphQL or DB name (as with
    /// the raw kind), and an unknown one throws the same <see cref="BifrostExecutionError"/>
    /// here, before the dialect's own <see cref="SqlExpr.Col"/> validation runs. Value nodes
    /// (<see cref="SqlExpr.Lit"/>/<see cref="SqlExpr.Param"/>) are returned unchanged — they
    /// carry no identifier to resolve and lower to bound parameters.
    /// </summary>
    private static SqlExpr ResolveColumns(SqlExpr expr, IDbTable table) => expr switch
    {
        SqlExpr.Col col => new SqlExpr.Col(ResolveDependencyColumn(table, col.Name)),
        SqlExpr.Fn fn => new SqlExpr.Fn(fn.Name, fn.Args.Select(a => ResolveColumns(a, table)).ToList()),
        SqlExpr.Cast cast => new SqlExpr.Cast(ResolveColumns(cast.Operand, table), cast.TargetType),
        SqlExpr.Concat concat => new SqlExpr.Concat(concat.Parts.Select(p => ResolveColumns(p, table)).ToList()),
        SqlExpr.Case @case => new SqlExpr.Case(
            ResolveColumns(@case.Operand, table),
            @case.Branches
                .Select(b => new SqlExpr.CaseBranch(ResolveColumns(b.When, table), ResolveColumns(b.Then, table)))
                .ToList(),
            @case.Else is null ? null : ResolveColumns(@case.Else, table)),
        _ => expr
    };

    /// <summary>
    /// <paramref name="text"/> split at each <paramref name="separator"/> that is outside a
    /// <c>'...'</c> text literal, segments as written (untrimmed, empty ones included).
    /// <paramref name="unclosed"/> is true when the last literal never closes. A doubled
    /// <c>''</c> inside a literal closes and reopens it, so it needs no case of its own.
    /// </summary>
    internal static List<string> SplitOutsideLiterals(string text, char separator, out bool unclosed)
    {
        var segments = new List<string>();
        var start = 0;
        unclosed = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\'')
                unclosed = !unclosed;
            else if (text[i] == separator && !unclosed)
            {
                segments.Add(text[start..i]);
                start = i + 1;
            }
        }
        segments.Add(text[start..]);
        return segments;
    }

    /// <summary>
    /// The refusal of a raw-SQL column whose text holds a comment, or a statement separator
    /// outside a text literal, or null. <see cref="RenderSqlExpression"/> refuses it on every
    /// read; model load reports it.
    /// </summary>
    internal string? ControlTokenProblem()
        => SplitOutsideLiterals(ExpressionOrProvider, ';', out var unclosed).Count > 1
            || unclosed
            || ExpressionOrProvider.Contains("--", StringComparison.Ordinal)
            || ExpressionOrProvider.Contains("/*", StringComparison.Ordinal)
            || ExpressionOrProvider.Contains("*/", StringComparison.Ordinal)
            ? $"Computed SQL column '{Name}' contains unsupported SQL control tokens."
            : null;

    /// <summary>
    /// DEPRECATED — renders a raw-SQL (<see cref="ComputedColumnKind.Sql"/>) computed column
    /// by verbatim emission of the author string with <c>{column}</c> substitution, guarded
    /// only by a lexical token blocklist. This is the injection surface this feature is
    /// migrating off; use <see cref="ComputedColumnKind.Expression"/> + <see cref="RenderExpression"/>,
    /// which parameterizes every value and has no verbatim path. Retained (admin-gated at
    /// config-collection) for backward compatibility only.
    /// </summary>
    [Obsolete(RawSqlDeprecationMessage, error: false)]
    public string RenderSqlExpression(IDbTable table, ISqlDialect dialect, string? tableAlias = null)
    {
        if (Kind != ComputedColumnKind.Sql)
            throw new InvalidOperationException("Only SQL computed columns can render SQL expressions.");

        if (ControlTokenProblem() is { } problem)
            throw new BifrostExecutionError(problem);

        return PlaceholderPattern.Replace(ExpressionOrProvider, match =>
        {
            var requested = match.Groups["name"].Value;
            var dbColumn = ResolveDependencyColumn(table, requested);
            var escaped = dialect.EscapeIdentifier(dbColumn);
            return string.IsNullOrWhiteSpace(tableAlias)
                ? escaped
                : $"{dialect.EscapeIdentifier(tableAlias)}.{escaped}";
        });
    }

    /// <summary>
    /// The DB columns this computed column reads: its declared <see cref="Dependencies"/> plus,
    /// for an <see cref="ComputedColumnKind.Expression"/> column, every <see cref="SqlExpr.Col"/>
    /// in its <see cref="Expression"/> tree. The read guards check these, so a host-built
    /// definition whose declared dependencies omit a column the tree reads cannot evaluate over a
    /// refused or masked value. Empty when nothing names an input.
    /// </summary>
    public IReadOnlyList<string> InputColumns(IDbTable table)
    {
        var inputs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dependency in Dependencies)
        {
            var column = ResolveDependencyColumn(table, dependency);
            if (seen.Add(column))
                inputs.Add(column);
        }
        if (Expression is not null)
        {
            foreach (var name in ExpressionColumns(Expression))
            {
                var column = ResolveDependencyColumn(table, name);
                if (seen.Add(column))
                    inputs.Add(column);
            }
        }
        return inputs;
    }

    // Exhaustive over the closed SqlExpr hierarchy: a new node type fails loudly here rather than
    // hiding its columns from the read guards.
    private static IEnumerable<string> ExpressionColumns(SqlExpr expr) => expr switch
    {
        SqlExpr.Col col => new[] { col.Name },
        SqlExpr.Param or SqlExpr.Lit => Array.Empty<string>(),
        SqlExpr.Fn fn => fn.Args.SelectMany(ExpressionColumns),
        SqlExpr.Cast cast => ExpressionColumns(cast.Operand),
        SqlExpr.Concat concat => concat.Parts.SelectMany(ExpressionColumns),
        SqlExpr.Case @case => ExpressionColumns(@case.Operand)
            .Concat(@case.Branches.SelectMany(b => ExpressionColumns(b.When).Concat(ExpressionColumns(b.Then))))
            .Concat(@case.Else is null ? Array.Empty<string>() : ExpressionColumns(@case.Else)),
        SqlExpr.DateAdd add => ExpressionColumns(add.Source).Concat(ExpressionColumns(add.Amount)),
        SqlExpr.DateDiff diff => ExpressionColumns(diff.Start).Concat(ExpressionColumns(diff.End)),
        SqlExpr.DatePart part => ExpressionColumns(part.Source),
        SqlExpr.JsonGet json => ExpressionColumns(json.Source),
        _ => throw new InvalidOperationException($"Unhandled SQL expression node '{expr.GetType().Name}'."),
    };

    public static string ResolveDependencyColumn(IDbTable table, string dependency)
    {
        if (table.GraphQlLookup.TryGetValue(dependency, out var byGraphQl))
            return byGraphQl.DbName;

        if (table.ColumnLookup.TryGetValue(dependency, out var byDb))
            return byDb.DbName;

        throw new BifrostExecutionError($"Computed column dependency '{dependency}' was not found on table '{table.GraphQlName}'.");
    }
}
