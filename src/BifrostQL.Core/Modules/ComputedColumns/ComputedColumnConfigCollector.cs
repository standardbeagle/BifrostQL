using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Eav;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;

namespace BifrostQL.Core.Modules.ComputedColumns;

public static class ComputedColumnConfigCollector
{
    /// <summary>
    /// Collects computed-column definitions for a table without model context.
    /// EAV <c>_meta</c> synthesis is skipped (it requires the model's
    /// <see cref="IDbModel.EavConfigs"/>); callers that must expose <c>_meta</c>
    /// use the <see cref="FromTable(IDbTable, IDbModel?)"/> overload.
    /// </summary>
    public static IReadOnlyList<ComputedColumnDefinition> FromTable(IDbTable table)
        => FromTable(table, null);

    // Memoized per table, keyed on the model and its EAV configs (both feed the result) and
    // on MetadataDictionary.Version, so a metadata write after load recomputes. Find runs
    // once per selected field during document parsing; without the memo a 40-column
    // selection re-parsed every computed, file-folder, state-machine, capability and EAV
    // config 40 times per node.
    private static readonly MetadataMemo<IReadOnlyList<ComputedColumnDefinition>> Memo = new();

    public static IReadOnlyList<ComputedColumnDefinition> FromTable(IDbTable table, IDbModel? model)
        => Memo.GetOrCompute(table, model, model?.EavConfigs, () => Collect(table, model));

    /// <summary>The table metadata keys that declare computed columns, in the order their fields are emitted.</summary>
    internal static readonly IReadOnlyList<string> DeclaredKeys = new[]
    {
        MetadataKeys.Computed.Sql,
        MetadataKeys.Computed.Expression,
        MetadataKeys.Computed.Provider,
        MetadataKeys.FileStorage.Folder,
    };

    /// <summary>
    /// The computed columns one of <see cref="DeclaredKeys"/> declares on <paramref name="table"/>.
    /// ModelConfigValidator reads the keys one by one through this, so it can name the one at fault.
    /// </summary>
    internal static IReadOnlyList<ComputedColumnDefinition> Declared(IDbTable table, string key)
    {
        var raw = table.GetMetadataValue(key);
        return key switch
        {
            MetadataKeys.Computed.Sql => ParseSql(raw).ToList(),
            MetadataKeys.Computed.Expression => ParseExpression(raw).ToList(),
            MetadataKeys.Computed.Provider => ParseProvider(raw).ToList(),
            MetadataKeys.FileStorage.Folder => FileFolderComputedColumnCollector.FromTable(table),
            _ => throw new System.Diagnostics.UnreachableException(key),
        };
    }

    private static IReadOnlyList<ComputedColumnDefinition> Collect(IDbTable table, IDbModel? model)
    {
        var result = DeclaredKeys.SelectMany(key => Declared(table, key)).ToList();
        AddStateMachineTransitions(table, result);
        AddRowCapabilities(table, result);
        AddEavMeta(table, model, result);
        GuardRawSql(table, model, result);
        return result.AsReadOnly();
    }

    /// <summary>
    /// Admin-gates the deprecated raw-SQL (<see cref="ComputedColumnKind.Sql"/>) kind at
    /// config-collection time: a table carrying a raw-SQL computed column is REJECTED unless
    /// the model turns on raw SQL (<c>raw-sql: enabled</c>) — the same model-level privilege
    /// signal <see cref="Schema.SchemaGenerator.IsRawSqlEnabled"/> reads for the raw-query
    /// feature. Enabling raw SQL is a deliberate operator/admin decision, so a config assembled
    /// without it can never smuggle a verbatim-SQL computed column onto a table; the failure
    /// surfaces here (schema build / dispatch collection), not at query time.
    ///
    /// The model-LESS overload skips the check: it has no privilege signal to read and is a
    /// lower-level parsing primitive. The runtime paths that turn metadata into a live schema
    /// (<see cref="Schema.TableSchemaGenerator"/>, <see cref="Resolvers.BifrostDispatcher"/>)
    /// all pass the model, so the gate holds where it matters. ModelConfigValidator reports the
    /// same refusal (<see cref="RawSqlProblem"/>) first, as the configuration fault it is.
    /// </summary>
    private static void GuardRawSql(IDbTable table, IDbModel? model, List<ComputedColumnDefinition> result)
    {
        if (model is not null && RawSqlProblem(table, model, result) is { } problem)
            throw new BifrostExecutionError(problem);
    }

    /// <summary>Why <paramref name="definitions"/> need raw SQL that <paramref name="model"/> does not enable, or null.</summary>
    internal static string? RawSqlProblem(IDbTable table, IDbModel model, IReadOnlyList<ComputedColumnDefinition> definitions)
    {
        // Check for a raw-SQL column BEFORE reading model metadata: the vast majority of tables
        // carry none, and the model's metadata is only relevant when one is present.
        // CS0618: the deprecated raw-SQL kind stays admin-gated and functional; this gate is the
        // very code that admin-gates it, so its reference to the [Obsolete] member is intentional.
#pragma warning disable CS0618
        var rawColumn = definitions.FirstOrDefault(d => d.Kind == ComputedColumnKind.Sql);
#pragma warning restore CS0618
        if (rawColumn is null || Schema.SchemaGenerator.IsRawSqlEnabled(model))
            return null;

        return
            $"Table '{table.GraphQlName}' declares a raw-SQL computed column '{rawColumn.Name}' via the " +
            $"deprecated '{MetadataKeys.Computed.Sql}' metadata, but raw SQL is not enabled on this model. " +
            $"Raw-SQL computed columns are an injection surface and are admin-gated: enable " +
            $"'{MetadataKeys.RawSql.Enabled}' at the model level, or migrate the column to the structured " +
            $"'{MetadataKeys.Computed.Expression}' kind, which has no verbatim-SQL path.";
    }

    /// <summary>
    /// Emits the read-only <c>_meta</c> and <c>_metaTruncated</c> provider columns on tables that are EAV
    /// parents (an <see cref="Model.AppSchema.EavConfig"/> names them as parent).
    /// Requires model context — skipped when <paramref name="model"/> is null.
    /// The single PK column (DB name) is declared as the dependency so it is
    /// projected for the provider to read. Composite-PK parents are skipped (the
    /// provider also guards this), since the meta foreign key is single-column.
    /// </summary>
    private static void AddEavMeta(IDbTable table, IDbModel? model, List<ComputedColumnDefinition> result)
    {
        if (model is null)
            return;

        var isParent = model.EavConfigs.Any(e =>
            string.Equals(e.ParentTableDbName, table.DbName, StringComparison.OrdinalIgnoreCase));
        if (!isParent)
            return;

        var keyColumns = table.KeyColumns.ToArray();
        if (keyColumns.Length != 1)
            return;

        result.Add(new ComputedColumnDefinition(
            EavMetaProvider.FieldName,
            EavMetaProvider.FieldType,
            ComputedColumnKind.Provider,
            EavMetaProvider.ProviderName,
            new[] { keyColumns[0].DbName }));
        result.Add(new ComputedColumnDefinition(
            EavMetaTruncatedProvider.FieldName,
            EavMetaTruncatedProvider.FieldType,
            ComputedColumnKind.Provider,
            EavMetaTruncatedProvider.ProviderName,
            new[] { keyColumns[0].DbName }));
    }

    /// <summary>
    /// Emits the read-only <c>_availableTransitions</c> provider column on tables
    /// that carry state-machine metadata. Tables without it are unaffected. Its
    /// dependencies are the state column and every <c>transition-not-by</c> column, so
    /// the provider can judge the caller without the caller selecting them.
    /// </summary>
    private static void AddStateMachineTransitions(IDbTable table, List<ComputedColumnDefinition> result)
    {
        var definition = StateMachineConfigCollector.FromTable(table);
        if (definition is null)
            return;

        result.Add(new ComputedColumnDefinition(
            StateMachineTransitionsProvider.FieldName,
            StateMachineTransitionsProvider.FieldType,
            ComputedColumnKind.Provider,
            StateMachineTransitionsProvider.ProviderName,
            new[] { definition.StateColumn }
                .Concat(definition.Transitions.SelectMany(t => t.DistinctActorColumns))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()));
    }

    private static void AddRowCapabilities(IDbTable table, List<ComputedColumnDefinition> result)
    {
        // A table whose policy cannot be parsed contributes no `_can`: the data path
        // already refuses such a table with its own "policy could not be evaluated"
        // error, and the collector must not turn that into a raw exception during
        // schema or selection building (ReferencedGrants makes the same choice).
        TablePolicy policy;
        try
        {
            policy = PolicyConfigCollector.FromTable(table);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        var dependencies = RowCapabilityProvider.DependencyColumns(policy);
        if (dependencies.Count == 0 && !WriteScope.AppliesTo(table) && !WriteWhen.AppliesTo(table))
            return;

        result.Add(new ComputedColumnDefinition(
            RowCapabilityProvider.FieldName,
            RowCapabilityProvider.FieldType,
            ComputedColumnKind.Provider,
            RowCapabilityProvider.ProviderName,
            dependencies));
    }

    public static ComputedColumnDefinition? Find(IDbTable table, string graphQlName)
        => Find(table, graphQlName, null);

    public static ComputedColumnDefinition? Find(IDbTable table, string graphQlName, IDbModel? model)
        => FromTable(table, model).FirstOrDefault(c => string.Equals(c.Name, graphQlName, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<ComputedColumnDefinition> ParseSql(string? raw)
    {
        foreach (var entry in SplitSqlEntries(raw))
        {
            var parts = ExpressionEntryParts(entry);
            var name = parts[0];
            var type = parts[1];
            var expression = parts[2];
            // CS0618: parsing the deprecated 'computed-sql' metadata into its Sql-kind definition
            // is the legitimate producer of the admin-gated raw-SQL path; suppress the deprecation
            // warning at this intentional reference.
#pragma warning disable CS0618
            yield return new ComputedColumnDefinition(
                name,
                type,
                ComputedColumnKind.Sql,
                expression,
                ExtractPlaceholders(expression));
#pragma warning restore CS0618
        }
    }

    private static IEnumerable<ComputedColumnDefinition> ParseExpression(string? raw)
    {
        foreach (var entry in SplitSqlEntries(raw))
        {
            var parts = ExpressionEntryParts(entry);
            var name = parts[0];
            var type = parts[1];
            var exprText = parts[2];
            SqlExpr expression;
            IReadOnlyList<string> dependencies;
            try
            {
                (expression, dependencies) = ComputedExpressionParser.Parse(exprText);
            }
            catch (SqlExprBuildException ex)
            {
                // A wrong argument count, refused by the builder's own check.
                throw new BifrostExecutionError($"Computed column entry '{entry}': {ex.Message}");
            }
            yield return new ComputedColumnDefinition(
                name,
                type,
                ComputedColumnKind.Expression,
                exprText,
                dependencies)
            {
                Expression = expression,
            };
        }
    }

    private static IEnumerable<ComputedColumnDefinition> ParseProvider(string? raw)
    {
        const string shape = "name:Type:provider[:depends=column,column]";
        // Provider entries hold names only, never a text literal, so a quote in one (a column
        // called owner's) does not protect a ';'.
        foreach (var entry in SplitEntries(raw))
        {
            var parts = entry.Split(':', 4, StringSplitOptions.TrimEntries);
            if (parts.Length < 3
                || !ComputedColumnDefinition.IsValidGraphQlName(parts[0])
                || parts[1].Length == 0
                || parts[2].Length == 0
                || (parts.Length == 4 && parts[3].Length > 0 && !parts[3].StartsWith("depends=", StringComparison.OrdinalIgnoreCase)))
                throw MalformedEntry(entry, shape);

            var name = parts[0];
            var type = parts[1];
            var provider = parts[2];
            var dependencies = parts.Length == 4 && parts[3].Length > 0
                ? SplitList(parts[3]["depends=".Length..])
                : Array.Empty<string>();

            yield return new ComputedColumnDefinition(
                name,
                type,
                ComputedColumnKind.Provider,
                provider,
                dependencies);
        }
    }

    private static IReadOnlyList<string> ExtractPlaceholders(string expression)
        => System.Text.RegularExpressions.Regex.Matches(expression, @"\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}")
            .Select(m => m.Groups["name"].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static IReadOnlyList<string> SplitList(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<string> SplitEntries(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// The entries of a key whose expressions hold text literals: a <c>;</c> inside <c>'...'</c>
    /// is part of the literal. A literal that never closes is refused.
    /// </summary>
    private static IEnumerable<string> SplitSqlEntries(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        var segments = ComputedColumnDefinition.SplitOutsideLiterals(raw, ';', out var unclosed);
        if (unclosed)
            throw new BifrostExecutionError(
                $"Computed column entry '{segments[^1].Trim()}' has an unclosed '...' text literal; " +
                "close it with a single quote, and write a quote inside the text as ''.");

        return segments.Select(e => e.Trim()).Where(e => e.Length > 0);
    }

    private static string[] ExpressionEntryParts(string entry)
    {
        var parts = entry.Split(':', 3, StringSplitOptions.TrimEntries);
        if (parts.Length != 3
            || !ComputedColumnDefinition.IsValidGraphQlName(parts[0])
            || parts[1].Length == 0
            || parts[2].Length == 0)
            throw MalformedEntry(entry, "name:Type:expression");
        return parts;
    }

    /// <summary>The refusal of an entry that would otherwise declare no column.</summary>
    internal static BifrostExecutionError MalformedEntry(string entry, string shape)
        => new($"Computed column entry '{entry}' is not '{shape}'; the name must be a GraphQL name " +
            "and the other parts must not be empty.");

    /// <summary>
    /// Recursive-descent parser for the <see cref="MetadataKeys.Computed.Expression"/> grammar
    /// into an immutable <see cref="SqlExpr"/> tree. The grammar is deliberately small — column
    /// references, string/numeric literals, allow-listed function calls, and <c>||</c>
    /// concatenation — because the whole point of the Expression kind is that the author cannot
    /// express verbatim SQL: literals become <see cref="SqlExpr.Lit"/> (bound parameters at
    /// lowering) and bare identifiers become <see cref="SqlExpr.Col"/> (schema-validated). A
    /// function outside the closed allow-list (<see cref="SqlExprFunctions"/>) and a syntax error
    /// both fail with <see cref="BifrostExecutionError"/> at config-collection time.
    /// </summary>
    private static class ComputedExpressionParser
    {
        /// <summary>
        /// Maximum parenthesis/function-call nesting the recursive-descent parser will follow.
        /// This config is admin-authored at schema-build time (not attacker-reachable over the
        /// wire), but a pathologically deep expression would still recurse one physical stack
        /// frame per level and StackOverflow at startup — uncatchable in .NET. Bounding the
        /// depth BEFORE each descent turns that into a clean, actionable config error. Mirrors
        /// the RESP protocol-adapter aggregate-decoder cap (see protocol-adapter invariant 6).
        /// </summary>
        private const int MaxNestingDepth = 32;

        public static (SqlExpr Expression, IReadOnlyList<string> Dependencies) Parse(string text)
        {
            var tokens = Tokenize(text);
            var position = 0;
            var dependencies = new List<string>();
            // Depth starts at the top-level frame and is threaded (never reset) through the
            // recursive descent below.
            var expression = ParseConcat(tokens, ref position, dependencies, depth: 1);
            if (position != tokens.Count)
                throw new BifrostExecutionError(
                    $"Computed expression '{text}' has unexpected trailing input near token '{tokens[position].Text}'.");

            var distinct = dependencies.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return (expression, distinct);
        }

        private static SqlExpr ParseConcat(IReadOnlyList<Token> tokens, ref int position, List<string> dependencies, int depth)
        {
            // Checked at the recursive entry (each parenthesis/function-arg descent lands here one
            // level deeper) BEFORE any further descent, so an over-nested expression is rejected
            // instead of overflowing the stack.
            if (depth > MaxNestingDepth)
                throw new BifrostExecutionError(
                    $"Computed expression exceeds the maximum nesting depth of {MaxNestingDepth}; " +
                    "flatten the parentheses/function nesting in the 'computed-expr' configuration.");

            var parts = new List<SqlExpr> { ParsePrimary(tokens, ref position, dependencies, depth) };
            while (position < tokens.Count && tokens[position].Kind == TokenKind.Concat)
            {
                position++;
                parts.Add(ParsePrimary(tokens, ref position, dependencies, depth));
            }
            return parts.Count == 1 ? parts[0] : new SqlExpr.Concat(parts);
        }

        private static SqlExpr ParsePrimary(IReadOnlyList<Token> tokens, ref int position, List<string> dependencies, int depth)
        {
            if (position >= tokens.Count)
                throw new BifrostExecutionError("Computed expression ended unexpectedly; an operand was required.");

            var token = tokens[position];
            switch (token.Kind)
            {
                case TokenKind.String:
                    position++;
                    return new SqlExpr.Lit(token.Text);

                case TokenKind.Number:
                    position++;
                    return new SqlExpr.Lit(ParseNumber(token.Text));

                case TokenKind.LParen:
                    position++;
                    var inner = ParseConcat(tokens, ref position, dependencies, depth + 1);
                    Expect(tokens, ref position, TokenKind.RParen);
                    return inner;

                case TokenKind.Identifier:
                    position++;
                    // A '(' immediately after the identifier makes it a function call; otherwise
                    // it is a column reference (and therefore a declared dependency).
                    if (position < tokens.Count && tokens[position].Kind == TokenKind.LParen)
                    {
                        position++;
                        var function = token.Text.ToUpperInvariant();
                        if (SqlExprFunctions.UnknownProblem(function) is { } unknown)
                            throw new BifrostExecutionError(unknown);
                        var args = new List<SqlExpr>();
                        if (position < tokens.Count && tokens[position].Kind != TokenKind.RParen)
                        {
                            args.Add(ParseConcat(tokens, ref position, dependencies, depth + 1));
                            while (position < tokens.Count && tokens[position].Kind == TokenKind.Comma)
                            {
                                position++;
                                args.Add(ParseConcat(tokens, ref position, dependencies, depth + 1));
                            }
                        }
                        Expect(tokens, ref position, TokenKind.RParen);
                        SqlExprFunctions.ValidateCall(function, args.Count);
                        return new SqlExpr.Fn(function, args);
                    }

                    dependencies.Add(token.Text);
                    return new SqlExpr.Col(token.Text);

                default:
                    throw new BifrostExecutionError(
                        $"Computed expression has an unexpected token '{token.Text}' where an operand was required.");
            }
        }

        private static object ParseNumber(string text)
        {
            try
            {
                return text.Contains('.', StringComparison.Ordinal)
                    ? decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture)
                    : long.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new BifrostExecutionError($"Computed expression has an invalid numeric literal '{text}'.");
            }
        }

        private static void Expect(IReadOnlyList<Token> tokens, ref int position, TokenKind kind)
        {
            if (position >= tokens.Count || tokens[position].Kind != kind)
                throw new BifrostExecutionError($"Computed expression is missing an expected '{kind}' token.");
            position++;
        }

        private enum TokenKind { Identifier, String, Number, LParen, RParen, Comma, Concat }

        private readonly record struct Token(TokenKind Kind, string Text);

        private static IReadOnlyList<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                }
                else if (c == '\'')
                {
                    // Single-quoted string; a doubled '' is an escaped quote.
                    i++;
                    var sb = new System.Text.StringBuilder();
                    while (i < text.Length)
                    {
                        if (text[i] == '\'')
                        {
                            if (i + 1 < text.Length && text[i + 1] == '\'')
                            {
                                sb.Append('\'');
                                i += 2;
                                continue;
                            }
                            i++;
                            break;
                        }
                        sb.Append(text[i]);
                        i++;
                    }
                    tokens.Add(new Token(TokenKind.String, sb.ToString()));
                }
                else if (c == '(') { tokens.Add(new Token(TokenKind.LParen, "(")); i++; }
                else if (c == ')') { tokens.Add(new Token(TokenKind.RParen, ")")); i++; }
                else if (c == ',') { tokens.Add(new Token(TokenKind.Comma, ",")); i++; }
                else if (c == '|' && i + 1 < text.Length && text[i + 1] == '|')
                {
                    tokens.Add(new Token(TokenKind.Concat, "||"));
                    i += 2;
                }
                else if (char.IsDigit(c))
                {
                    var start = i;
                    while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.'))
                        i++;
                    tokens.Add(new Token(TokenKind.Number, text[start..i]));
                }
                else if (c == '_' || char.IsLetter(c))
                {
                    var start = i;
                    while (i < text.Length && (text[i] == '_' || char.IsLetterOrDigit(text[i])))
                        i++;
                    tokens.Add(new Token(TokenKind.Identifier, text[start..i]));
                }
                else
                {
                    throw new BifrostExecutionError($"Computed expression contains an unsupported character '{c}'.");
                }
            }
            return tokens;
        }
    }
}
