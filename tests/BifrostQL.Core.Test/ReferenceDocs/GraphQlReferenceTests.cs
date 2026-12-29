using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.Types;
using GraphQL.Utilities;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.ReferenceDocs;

/// <summary>
/// Generates the client contract regions of <c>reference/graphql-api.md</c> and the full SDL in
/// <c>reference/graphql-sample-schema.md</c> from the schema generator itself, run over a real
/// (in-memory SQLite) database loaded the way a host loads one.
/// </summary>
/// <remarks>
/// <see cref="Modules.ModuleApiRegistry"/> is process-wide, but the one test that registers a
/// probe module (<c>ModuleApiRegistrationTests</c>) gates it on a metadata key the sample never
/// carries, so a parallel run cannot add arguments to the printed SDL.
/// </remarks>
[Trait("Category", ReferenceDocFile.Category)]
public sealed partial class GraphQlReferenceTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_reference_docs;Mode=Memory;Cache=Shared";

    /// <summary>The sample database every generated example is printed from.</summary>
    internal const string SampleDdl = """
        CREATE TABLE customers (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            email TEXT,
            created_at TEXT NOT NULL
        );
        CREATE TABLE orders (
            id INTEGER PRIMARY KEY,
            customer_id INTEGER NOT NULL REFERENCES customers(id),
            status TEXT NOT NULL,
            total REAL NOT NULL,
            notes TEXT,
            deleted_at TEXT
        );
        """;

    /// <summary>Metadata rules applied to the sample, in the syntax of <c>BifrostQL:Metadata</c>.</summary>
    internal static readonly string[] SampleMetadata =
    {
        "main.orders { soft-delete: deleted_at }",
    };

    /// <summary>
    /// What each column operator does. Hand-written, but owned by this test: a new operator in
    /// <see cref="FilterOperators.ColumnOperators"/> fails the build of the page until it is described.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> OperatorMeaning = new Dictionary<string, string>
    {
        [FilterOperators.Eq] = "Equal to the value.",
        [FilterOperators.Neq] = "Not equal to the value.",
        [FilterOperators.Lt] = "Less than.",
        [FilterOperators.Lte] = "Less than or equal to.",
        [FilterOperators.Gt] = "Greater than.",
        [FilterOperators.Gte] = "Greater than or equal to.",
        [FilterOperators.In] = "Equal to any value in the list.",
        [FilterOperators.NIn] = "Equal to none of the values in the list.",
        [FilterOperators.Between] = "Between the two list values, inclusive (`[low, high]`).",
        [FilterOperators.NBetween] = "Outside the two list values.",
        [FilterOperators.Contains] = "Contains the text (the value is matched literally; `%` and `_` are escaped).",
        [FilterOperators.NContains] = "Does not contain the text.",
        [FilterOperators.StartsWith] = "Starts with the text.",
        [FilterOperators.NStartsWith] = "Does not start with the text.",
        [FilterOperators.EndsWith] = "Ends with the text.",
        [FilterOperators.NEndsWith] = "Does not end with the text.",
        [FilterOperators.IContains] = "Contains the text, ignoring case (`ILIKE` on PostgreSQL, `LOWER(col) LIKE LOWER(pattern)` on the others; escaped like `_contains`).",
        [FilterOperators.IStartsWith] = "Starts with the text, ignoring case.",
        [FilterOperators.IEndsWith] = "Ends with the text, ignoring case.",
        [FilterOperators.Like] = "SQL `LIKE` with the client's own `%` / `_` wildcards.",
        [FilterOperators.NLike] = "SQL `NOT LIKE`.",
        [FilterOperators.Null] = "`true`: the column is NULL. `false`: it is not.",
    };

    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;
    private ISchema _schema = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await using (var cmd = new SqliteCommand("DROP TABLE IF EXISTS orders; DROP TABLE IF EXISTS customers;" + SampleDdl, _keepAlive))
            await cmd.ExecuteNonQueryAsync();

        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(SampleMetadata));
        _model = await loader.LoadAsync();
        _schema = DbSchema.FromModel(_model);
        _schema.Initialize();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public void GraphQlApiPage_MatchesTheSchemaGenerator()
    {
        var page = ReferenceDocFile.Open("reference/graphql-api.md");
        page.Region("filter-operators", FilterOperatorTable());
        page.Region("generated-names", GeneratedNameTable());
        page.Region("limits", LimitsTable());
        page.Region("error-codes", ErrorCodeTable());
        page.Region("sample-ddl", "```sql\n" + SampleDdl.Trim() + "\n```\n\n```json\n\"Metadata\": [\n"
            + string.Join(",\n", SampleMetadata.Select(r => $"  \"{r}\"")) + "\n]\n```");
        page.Region("sample-orders-fields", "```graphql\n" + RootFieldsFor("orders") + "\n```");
        page.Complete();
    }

    [Fact]
    public void SampleSchemaPage_IsTheGeneratedSdl()
    {
        var page = ReferenceDocFile.Open("reference/graphql-sample-schema.md");
        page.Region("sample-sdl", "```graphql\n" + _schema.Print().Trim() + "\n```");
        page.Complete();
    }

    /// <summary>
    /// The error-code table enumerates <c>*Code</c> constants, so a code written as an inline
    /// literal would reach clients undocumented. Every <c>ErrorCode = "…"</c> / <c>errorCode: "…"</c>, and every code passed to
    /// <c>BifrostErrorSink.Sanitized</c>, in the libraries and dialect packages must name a constant instead.
    /// </summary>
    [Fact]
    public void ErrorCodes_AreNeverInlineLiterals()
    {
        var root = ReferenceDocFile.RepoRoot();
        var offenders = new List<string>();
        var anchors = 0;
        foreach (var project in new[] { "BifrostQL.Abstractions", "BifrostQL.Core", "BifrostQL.Server", "BifrostQL.Grpc", "BifrostQL.Oidc", "BifrostQL.Mcp", "data" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src", project), "*.cs", SearchOption.AllDirectories)
                         .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
            {
                var text = File.ReadAllText(file);
                anchors += ErrorCodeConstantAssignment().Matches(text).Count;
                foreach (Match m in InlineErrorCode().Matches(text))
                    offenders.Add($"{Path.GetRelativePath(root, file)}: {m.Value}");
            }
        }

        anchors.Should().BeGreaterThan(0, "the scan found the constant-based ErrorCode assignments it guards");
        offenders.Should().BeEmpty("a client-visible code must be a *Code constant so reference/graphql-api.md lists it");
    }

    private static string FilterOperatorTable()
    {
        static List<(string Op, string Type)> Fields(string gqlType) => FilterTypeGenerator.Generate(gqlType)
            .Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith('_'))
            .Select(l => (l[..l.IndexOf(':')], l[(l.IndexOf(':') + 1)..].Trim().Replace("Int", "T")))
            .ToList();

        var everyScalar = Fields("Int").Select(f => f.Op).ToHashSet();
        var stringFields = Fields("String");

        FilterOperators.ColumnOperators.Should().BeEquivalentTo(stringFields.Select(f => f.Op),
            "the String filter input carries every column operator");
        OperatorMeaning.Keys.Should().BeEquivalentTo(FilterOperators.ColumnOperators,
            "every column operator is described on the reference page");

        return ReferenceDocFile.Table(
            new[] { "Operator", "Value type", "Available on", "Matches" },
            stringFields.Select(f => (IReadOnlyList<string>)new[]
            {
                $"`{f.Op}`",
                f.Op == FilterOperators.Null ? "`Boolean`" : $"`{f.Type.Replace("String", "T")}`",
                everyScalar.Contains(f.Op) ? "every scalar column" : "`String` columns",
                OperatorMeaning[f.Op],
            }));
    }

    private string GeneratedNameTable()
    {
        var orders = _model.Tables.Single(t => t.DbName == "orders");
        var names = GeneratedSchemaNames.For(_model, orders, new HashSet<IDbTable>());
        var printed = _schema.Print();

        return ReferenceDocFile.Table(
            new[] { "Name (for table `orders`)", "Kind", "Pattern" },
            names.Select(n =>
            {
                // Every listed name must exist in the printed schema: the table is examples, not claims.
                Regex.IsMatch(printed, $@"\b{Regex.Escape(n.Name)}\b").Should().BeTrue($"{n.Name} is in the generated SDL");
                return (IReadOnlyList<string>)new[]
                {
                    $"`{n.Name}`",
                    n.Space switch
                    {
                        GeneratedNameSpace.QueryField => "query field",
                        GeneratedNameSpace.MutationField => "mutation field",
                        _ => KindOf(n.Name),
                    },
                    $"`{n.Name.Replace(orders.GraphQlName, "<table>", StringComparison.Ordinal)}`",
                };
            }));
    }

    private string KindOf(string typeName) => _schema.AllTypes[typeName] switch
    {
        IInputObjectGraphType => "input type",
        EnumerationGraphType => "enum",
        _ => "object type",
    };

    /// <summary>
    /// The table's lines of the printed root types, so argument defaults and nullability read
    /// exactly as introspection reports them.
    /// </summary>
    private string RootFieldsFor(string table)
    {
        var printed = _schema.Print().ReplaceLineEndings("\n");
        var sb = new StringBuilder();
        foreach (var root in new[] { "database", "databaseInput" })
        {
            var block = Regex.Match(printed, $@"^type {root} \{{\n(?<body>.*?)^\}}", RegexOptions.Multiline | RegexOptions.Singleline);
            block.Success.Should().BeTrue($"the SDL has the root type {root}");
            var lines = block.Groups["body"].Value.Split('\n')
                .Where(l => Regex.IsMatch(l, $@"^\s+{Regex.Escape(table)}(Aggregate|Pivot|History|_batch)?\(")).ToList();
            lines.Should().NotBeEmpty($"{root} has fields for {table}");
            if (sb.Length > 0)
                sb.Append("\n\n");
            sb.Append("type ").Append(root).Append(" {\n").AppendJoin('\n', lines).Append("\n}");
        }
        return sb.ToString();
    }

    private static string LimitsTable()
    {
        var depth = (int)typeof(BifrostQL.Server.BifrostSetupOptions).Assembly
            .GetType("BifrostQL.Server.GraphQlComplexityLimits", throwOnError: true)!
            .GetField("DefaultMaxDepth")!.GetRawConstantValue()!;

        var rows = new (string Limit, string Default, string Change)[]
        {
            ("Rows returned when `limit` is omitted", GqlObjectQuery.DefaultRowWindow.ToString(), "send `limit` (`limit: 0` returns no rows)"),
            ("Row ceiling (`limit: -1` and any larger `limit` are clamped to it)", GqlObjectQuery.DefaultMaxQueryRows.ToString("N0", System.Globalization.CultureInfo.InvariantCulture), "model metadata `max-query-rows`; read it at runtime from `_maxQueryRows`"),
            ("Actions in one `<table>_batch`, `delta`, `save` or `sync`", BatchMutationPipeline.DefaultMaxBatchSize.ToString(), "table metadata `batch-max-size`"),
            ("Selection nesting depth", depth.ToString(), "host setting `BifrostQL:MaxQueryDepth`"),
            ("Query complexity (field count)", "off", "host setting `BifrostQL:MaxQueryComplexity`"),
            ("Operation id length (`_operationId` / `Idempotency-Key`)", OperationIdConfig.MaxLength + " characters", "fixed"),
        };
        return ReferenceDocFile.Table(new[] { "Limit", "Default", "How to change" },
            rows.Select(r => (IReadOnlyList<string>)new[] { r.Limit, r.Default, r.Change }));
    }

    private static string ErrorCodeTable()
    {
        var assemblies = new[]
        {
            typeof(BifrostExecutionError).Assembly,
            typeof(GqlObjectQuery).Assembly,
            typeof(BifrostQL.Server.BifrostSetupOptions).Assembly,
        };
        var codes = assemblies.SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(f => f is { IsLiteral: true } && f.FieldType == typeof(string) && f.Name.EndsWith("Code", StringComparison.Ordinal))
            .Select(f => (Field: f, Value: (string)f.GetRawConstantValue()!))
            .Where(c => CodeShape().IsMatch(c.Value))
            .GroupBy(c => c.Value)
            .Select(g => g.OrderByDescending(c => XmlDocs.Summary(c.Field) is not null).First())
            .OrderBy(c => c.Value, StringComparer.Ordinal)
            .ToList();

        codes.Should().Contain(c => c.Value == BifrostExecutionError.DatabaseErrorCode);
        return ReferenceDocFile.Table(new[] { "`extensions.code`", "Meaning" },
            codes.Select(c => (IReadOnlyList<string>)new[] { $"`{c.Value}`", ClientMeaning(XmlDocs.Summary(c.Field)) }));
    }

    /// <summary>
    /// The constants' summaries open with "<c>ErrorCode</c> for …" / "The error code … raises when …",
    /// which reads as maintainer text on a client page; keep what follows.
    /// </summary>
    private static string ClientMeaning(string? summary)
    {
        if (string.IsNullOrEmpty(summary))
            return "";
        var trimmed = MaintainerPrefix().Replace(summary, "");
        return trimmed.Length == 0 ? summary : char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
    }

    [GeneratedRegex(@"^(`[^`]*ErrorCode`|Error code carried by|The error code)\s+(for|marking|a dialect attaches|carried by)?\s*")]
    private static partial Regex MaintainerPrefix();

    [GeneratedRegex(@"^[A-Z][A-Z_]{2,}$")]
    private static partial Regex CodeShape();

    // `ErrorCode = "X"`, `errorCode: "X"`, or "X" as the trailing errorCode argument of
    // BifrostErrorSink.Sanitized(wire, detail, site, errorCode), which may wrap lines. String
    // literals are stepped over whole: a detail such as $"…'{t}'; …" carries a semicolon.
    [GeneratedRegex(@"(?:\bErrorCode\s*=|\berrorCode\s*:)\s*""[A-Z][A-Z_]+""|\bSanitized\((?:""(?:[^""\\]|\\.)*""|[^;""])*?,\s*""[A-Z][A-Z_]{2,}""\s*\)")]
    private static partial Regex InlineErrorCode();

    [GeneratedRegex(@"\bErrorCode\s*=\s*[A-Z]\w*Code\b")]
    private static partial Regex ErrorCodeConstantAssignment();
}
