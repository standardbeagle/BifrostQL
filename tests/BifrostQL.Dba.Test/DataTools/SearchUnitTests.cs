using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.DataTools;
using BifrostQL.Dba.DataTools.Search;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.DataTools;

/// <summary>
/// The whole-database search's pure parts: the payload parser, the in-memory matcher (one fact
/// per object kind), the facets, and the per-table content statement (terms only ever parameters,
/// the rows + 1 window, the clause rules, the per-engine text expression).
/// </summary>
public sealed class SearchUnitTests
{
    private static DbaSearchRequest Request(params DbaSearchClause[] clauses) => new(
        clauses, new HashSet<string>(), new HashSet<string>(), [], [], [], [], [], [], true, true, 50);

    private static DbaSearchClause Any(string text, string mode = "contains") => new(false, [new DbaSearchAtom("any", text, mode)]);
    private static DbaSearchClause Not(string text) => new(true, [new DbaSearchAtom("any", text, "contains")]);
    private static DbaSearchClause Field(string field, string text, string mode = "contains") => new(false, [new DbaSearchAtom(field, text, mode)]);

    // ---- payload --------------------------------------------------------------------------

    private static DbaSearchRequest Parse(string json) => DbaPayload.Search(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void The_payload_reads_clauses_scopes_and_switches_with_defaults()
    {
        var r = Parse("""
            {"clauses":[{"anyOf":[{"text":"email"},{"field":"table","text":"ord","mode":"prefix"}]},{"negated":true,"anyOf":[{"text":"backup"}]}],
             "kinds":["column","content"],"excludeSchemas":["audit"],"tables":["sales.orders"],"types":["text"],"content":false,"limit":20}
            """);
        r.Clauses.Should().HaveCount(2);
        r.Clauses[0].AnyOf.Should().Equal(new DbaSearchAtom("any", "email", "contains"), new DbaSearchAtom("table", "ord", "prefix"));
        r.Clauses[1].Negated.Should().BeTrue();
        r.Kinds.Should().BeEquivalentTo(["column", "content"]);
        r.ExcludeSchemas.Should().Equal("audit");
        r.Tables.Should().Equal("sales.orders");
        r.Types.Should().Equal("text");
        r.Content.Should().BeFalse();
        r.IncludeHidden.Should().BeTrue("absent means the default, which shows hidden objects like the column search");
        r.Limit.Should().Be(20);
    }

    [Theory]
    [InlineData("{}", "requires a term or a scope")]
    [InlineData("""{"clauses":[]}""", "requires a term or a scope")]
    [InlineData("""{"clauses":[{"anyOf":[]}]}""", "at least one term")]
    [InlineData("""{"clauses":[{"anyOf":[{"text":"  "}]}]}""", "requires 'text'")]
    [InlineData("""{"clauses":[{"anyOf":[{"text":"a","field":"widget"}]}]}""", "'field' must be")]
    [InlineData("""{"clauses":[{"anyOf":[{"text":"a","mode":"regex"}]}]}""", "'mode' must be")]
    [InlineData("""{"clauses":[{"anyOf":[{"text":"a","extra":1}]}]}""", "unknown property")]
    [InlineData("""{"kinds":["widget"]}""", "'kinds' must be")]
    [InlineData("""{"kinds":["table"],"surprise":true}""", "unknown property")]
    [InlineData("""{"kinds":["table"],"limit":501}""", "'limit' must be")]
    [InlineData("""{"clauses":"email"}""", "'clauses' must be")]
    public void The_payload_refuses_what_it_cannot_read_without_echoing_the_value(string json, string message)
    {
        var act = () => Parse(json);
        act.Should().Throw<ArgumentException>().Which.Message.Should().Contain(message).And.NotContain("widget").And.NotContain("regex");
    }

    [Fact]
    public void The_payload_caps_term_length_and_clause_count()
    {
        var longText = new string('x', DbaSearchRequest.MaxTextLength + 1);
        ((Action)(() => Parse($$"""{"clauses":[{"anyOf":[{"text":"{{longText}}"}]}]}"""))).Should().Throw<ArgumentException>();
        var clauses = string.Join(",", Enumerable.Repeat("""{"anyOf":[{"text":"a"}]}""", DbaSearchRequest.MaxClauses + 1));
        ((Action)(() => Parse($$"""{"clauses":[{{clauses}}]}"""))).Should().Throw<ArgumentException>();
    }

    // ---- matcher --------------------------------------------------------------------------

    private static readonly SearchObject[] Catalog =
    [
        new("schema", null, "sales", null, "sales", null, null, null),
        new("table", null, "sales", null, "orders", null, null, "Customer orders"),
        new("view", "materialized", "sales", null, "open_orders", null, "SELECT * FROM orders WHERE status = 'open'", null),
        new("column", "key", "sales", "orders", "order_id", "int", null, null, "int", "number"),
        new("column", null, "sales", "orders", "status", "varchar", null, "Order state", "varchar", "text"),
        new("column", null, "audit", "log", "status", "text", null, null, "text", "text", HiddenInApi: true),
        new("index", "unique", "sales", "orders", "ix_orders_status", "status", null, null),
        new("constraint", "foreign-key", "sales", "orders", "fk_orders_customer", "sales.customers", null, null),
        new("constraint", "check", "sales", "orders", "ck_orders_total", null, "CHECK (total >= 0)", null),
        new("procedure", null, "sales", null, "close_orders", "", "UPDATE orders SET status = 'closed'", null),
        new("function", null, "sales", null, "order_total", "integer", "SELECT sum(x)", null),
        new("trigger", null, "sales", "orders", "trg_orders_audit", null, "INSERT INTO audit.log", null),
        new("sequence", null, "sales", null, "orders_seq", null, null, null),
        new("type", "enum", "sales", null, "order_state", "open, closed", null, null),
    ];

    private static List<string> Names(DbaSearchRequest r) => SearchMatcher.Run(Catalog, r).Select(m => $"{m.Object.Kind}:{m.Object.Name}").ToList();

    [Theory]
    [InlineData("schema", "sales", "schema:sales")]
    [InlineData("table", "orders", "table:orders")]
    [InlineData("view", "open", "view:open_orders")]
    [InlineData("column", "order_id", "column:order_id")]
    [InlineData("index", "ix_", "index:ix_orders_status")]
    [InlineData("constraint", "ck_", "constraint:ck_orders_total")]
    [InlineData("fk", "customers", "constraint:fk_orders_customer")]
    [InlineData("procedure", "close", "procedure:close_orders")]
    [InlineData("function", "total", "function:order_total")]
    [InlineData("trigger", "trg", "trigger:trg_orders_audit")]
    [InlineData("sequence", "seq", "sequence:orders_seq")]
    public void An_object_operator_matches_only_its_kind(string field, string text, string expected)
    {
        Names(Request(Field(field, text))).Should().Equal(expected);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("table")]
    [InlineData("view")]
    [InlineData("column")]
    [InlineData("index")]
    [InlineData("constraint")]
    [InlineData("procedure")]
    [InlineData("function")]
    [InlineData("trigger")]
    [InlineData("sequence")]
    [InlineData("type")]
    public void A_kind_scope_lists_every_object_of_that_kind_and_no_other(string kind)
    {
        var r = Request() with { Kinds = new HashSet<string> { kind } };
        var hits = SearchMatcher.Run(Catalog, r);
        hits.Should().NotBeEmpty().And.OnlyContain(m => m.Object.Kind == kind && m.MatchedIn == "scope");
        hits.Should().HaveCount(Catalog.Count(o => o.Kind == kind));
    }

    [Fact]
    public void A_word_matches_names_first_then_detail_comment_and_definition_and_says_where()
    {
        var matches = SearchMatcher.Run(Catalog, Request(Any("status")));
        matches.Select(m => (m.Object.Kind, m.Object.Name, m.MatchedIn)).Should().Equal(
            ("view", "open_orders", "definition"),
            ("column", "status", "name"),
            ("column", "status", "name"),
            ("index", "ix_orders_status", "name"),
            ("procedure", "close_orders", "definition"));
        matches[0].Snippet.Should().Be("SELECT * FROM orders WHERE status = 'open'");
        SearchMatcher.Run(Catalog, Request(Any("customer orders"))).Should().ContainSingle()
            .Which.Should().Match<SearchMatch>(m => m.Object.Name == "orders" && m.MatchedIn == "comment");
    }

    [Fact]
    public void Exact_and_prefix_apply_to_names_and_exact_never_reads_a_definition()
    {
        Names(Request(Any("status", "exact"))).Should().Equal("column:status", "column:status");
        // A prefix anchors names at their start and text at a word's start ("FROM orders", "Order state").
        Names(Request(Any("order", "prefix"))).Should().Equal(
            "table:orders", "view:open_orders", "column:order_id", "column:status", "procedure:close_orders",
            "function:order_total", "sequence:orders_seq", "type:order_state");
        Names(Request(Any("rders", "prefix"))).Should().BeEmpty("no name or word starts with rders");
    }

    [Fact]
    public void Clauses_are_anded_alternatives_ored_and_negation_removes()
    {
        Names(Request(Any("orders"), Not("seq"), Not("open"))).Should().NotContain(["sequence:orders_seq", "view:open_orders"]).And.Contain("table:orders");
        Names(Request(new DbaSearchClause(false, [new DbaSearchAtom("table", "orders", "exact"), new DbaSearchAtom("sequence", "seq", "contains")])))
            .Should().Equal("table:orders", "sequence:orders_seq");
        Names(Request(Field("table", "orders"), Field("column", "status"))).Should().BeEmpty("one object is never both a table and a column");
    }

    [Fact]
    public void Scopes_narrow_by_schema_table_type_and_hidden()
    {
        var all = Request(Any("status"));
        Names(all with { Schemas = ["AUDIT"] }).Should().Equal("column:status");
        Names(all with { ExcludeSchemas = ["audit"] }).Should().HaveCount(4);
        Names(all with { Tables = ["sales.orders"] }).Should().Equal("column:status", "index:ix_orders_status");
        Names(all with { Tables = ["orders"] }).Should().Equal("column:status", "index:ix_orders_status");
        Names(Request() with { Tables = ["orders"] }).Should().Contain("table:orders", "in: lists the table itself and what belongs to it");
        Names(all with { Types = ["text"] }).Should().Equal("column:status", "column:status");
        Names(all with { Types = ["varchar"] }).Should().Equal("column:status");
        Names(all with { ExcludeTypes = ["text"] }).Should().NotContain("column:status");
        Names(all with { IncludeHidden = false }).Should().ContainSingle(n => n == "column:status");
    }

    [Fact]
    public void Facets_count_every_match_and_every_content_hit()
    {
        var matches = SearchMatcher.Run(Catalog, Request(Any("order")));
        var content = new[] { new DbaContentHit("sales", "orders", "status", "text", "x", "1", [], "orders") };
        var facets = SearchMatcher.Facets(matches, content);
        facets.Kinds.Sum(f => f.Count).Should().Be(matches.Count + 1);
        facets.Kinds.Should().Contain(new DbaSearchFacet("content", 1));
        facets.Tables.Should().Contain(f => f.Value == "sales.orders" && f.Count > 1);
        facets.Families.Should().Contain(new DbaSearchFacet("number", 1));
    }

    [Fact]
    public void A_snippet_keeps_the_text_around_the_match_with_whitespace_folded()
    {
        var text = new string('a', 100) + "\n  needle \t" + new string('b', 100);
        var snippet = SearchMatcher.Snippet(text, "NEEDLE")!;
        snippet.Should().StartWith("…").And.EndWith("…").And.Contain(" needle ");
        snippet.Length.Should().BeLessThan(text.Length);
    }

    // ---- content statement ----------------------------------------------------------------

    private static readonly string[] ContentSchema =
    [
        // Declared types every engine's family map reads as text (varchar, text); the typed columns are SQL Server's names.
        "CREATE TABLE notes (id INTEGER PRIMARY KEY, body varchar(200), legacy text, amount int, due datetime2, ref uniqueidentifier, doc jsonb, blob varbinary(10), at time)",
        "CREATE TABLE pairs (a int NOT NULL, b int NOT NULL, label varchar(20), PRIMARY KEY (a, b))",
    ];

    private static async Task<IDbTable> TableAsync(string name)
    {
        var model = await DataToolsUnitTests.SqliteModelAsync(ContentSchema);
        return model.Tables.Single(t => t.DbName == name);
    }

    private static ContentPlan? Plan(BifrostDbProvider engine, IDbTable table, DbaSearchRequest r, int rows = 10)
    {
        var provider = DbaProviders.For(engine);
        var search = (SearchCore)provider.Search;
        return ContentSql.Plan(engine, provider.Dialect, table, table.Columns.OrderBy(c => c.OrdinalPosition).ToList(), r, rows, search.TextExpr);
    }

    public static IEnumerable<object[]> Engines() =>
        [[BifrostDbProvider.SqlServer], [BifrostDbProvider.PostgreSql], [BifrostDbProvider.MySql], [BifrostDbProvider.Sqlite]];

    [Trait("Category", "Fuzz")]
    [Theory]
    [InlineData(3), InlineData(11), InlineData(97), InlineData(2026), InlineData(20261212)]
    public async Task A_random_term_reaches_only_the_content_parameters(int seed)
    {
        var table = await TableAsync("notes");
        var random = new Random(seed);
        const string alphabet = "abcXYZ019_%'\"[]`;-/*\\ é中\t";
        foreach (var engine in new[] { BifrostDbProvider.SqlServer, BifrostDbProvider.PostgreSql, BifrostDbProvider.MySql, BifrostDbProvider.Sqlite })
        {
            for (var i = 0; i < 30; i++)
            {
                var term = "zq" + new string(Enumerable.Range(0, random.Next(1, 20)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
                foreach (var mode in DbaSearchRequest.Modes)
                {
                    var plan = Plan(engine, table, Request(Any(term, mode), Not(term + "x")))!;
                    plan.Sql.Should().NotContain("zq", "a term never enters the statement text");
                    plan.Parameters.Select(p => p.Value).OfType<string>().Should().Contain(v => v.Contains("zq"));
                    if (engine == BifrostDbProvider.SqlServer)
                        DataToolsUnitTests.ShouldBeOneTSqlStatement(plan.Sql);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task The_window_is_rows_plus_one_ordered_by_the_key(BifrostDbProvider engine)
    {
        var plan = Plan(engine, await TableAsync("pairs"), Request(Any("x")), rows: 7)!;
        var dialect = DbaProviders.For(engine).Dialect;
        plan.Sql.Should().EndWith(dialect.Pagination([dialect.EscapeIdentifier("a"), dialect.EscapeIdentifier("b")], 0, 8));
        plan.Keys.Select(k => k.DbName).Should().Equal("a", "b");
        plan.Sql.Should().StartWith($"SELECT {dialect.EscapeIdentifier("a")}, {dialect.EscapeIdentifier("b")}, {dialect.EscapeIdentifier("label")} AS {dialect.EscapeIdentifier("__search_c0")} FROM ");
    }

    // The fixture's declared types are read by each engine's own type map; "int" is a number on
    // these three (PostgreSQL spells it int4/integer, and its number search is pinned by the integration fact).
    [Theory]
    [InlineData(BifrostDbProvider.SqlServer)]
    [InlineData(BifrostDbProvider.MySql)]
    [InlineData(BifrostDbProvider.Sqlite)]
    public async Task A_key_column_that_is_also_searched_is_selected_under_its_own_name(BifrostDbProvider engine)
    {
        // "2" is a number: a and b (the key) are searched too. Selected twice under one name,
        // SQL Server refused ORDER BY [a] as ambiguous and every table read failed.
        var plan = Plan(engine, await TableAsync("pairs"), Request(Any("2")))!;
        var dialect = DbaProviders.For(engine).Dialect;
        plan.Columns.Select(c => c.Column.DbName).Should().Contain(["a", "b"]);
        var select = plan.Sql[..plan.Sql.IndexOf(" FROM ", StringComparison.Ordinal)];
        select.Should().Be("SELECT " + string.Join(", ",
            new[] { dialect.EscapeIdentifier("a"), dialect.EscapeIdentifier("b") }.Concat(
                plan.Columns.Select((c, i) => $"{dialect.EscapeIdentifier(c.Column.DbName)} AS {dialect.EscapeIdentifier(ContentSql.ReadAlias(i))}"))));
    }

    [Fact]
    public async Task A_word_searches_text_columns_and_a_number_or_day_or_guid_also_the_typed_ones()
    {
        var table = await TableAsync("notes");
        const BifrostDbProvider engine = BifrostDbProvider.SqlServer;
        Plan(engine, table, Request(Any("abc")))!.Columns.Select(c => c.Column.DbName).Should().Equal("body", "legacy");
        var number = Plan(engine, table, Request(Any("42")))!;
        number.Columns.Select(c => c.Column.DbName).Should().Equal("body", "legacy", "amount");
        number.Parameters.Should().Contain(p => p.Value is long && (long)p.Value == 42);
        Plan(engine, table, Request(Any("2026-12-01")))!.Columns.Select(c => c.Column.DbName).Should().Equal(["body", "legacy", "due"],
            "a day compares with date and datetime columns, never with a time column");
        var guid = Guid.NewGuid().ToString();
        Plan(engine, table, Request(Any(guid)))!.Columns.Select(c => c.Column.DbName).Should().Contain("ref");
        Plan(engine, table, Request(Any("42", "prefix")))!.Columns.Select(c => c.Column.DbName).Should().Equal(["body", "legacy"], "a prefix is text only");
    }

    [Fact]
    public async Task Sql_server_reads_legacy_text_through_a_cast_lower_accepts()
    {
        var plan = Plan(BifrostDbProvider.SqlServer, await TableAsync("notes"), Request(Any("abc")))!;
        plan.Sql.Should().Contain("LOWER(CAST([legacy] AS nvarchar(max)))").And.Contain("LOWER([body])");
        Plan(BifrostDbProvider.PostgreSql, await TableAsync("notes"), Request(Any("abc")))!.Sql.Should().NotContain("CAST(");
    }

    [Fact]
    public async Task Column_and_table_clauses_narrow_the_statement()
    {
        var table = await TableAsync("notes");
        const BifrostDbProvider engine = BifrostDbProvider.SqlServer;
        Plan(engine, table, Request(Any("abc"), Field("column", "body")))!.Columns.Select(c => c.Column.DbName).Should().Equal("body");
        Plan(engine, table, Request(Any("abc"), new DbaSearchClause(true, [new DbaSearchAtom("column", "body", "exact")])))!
            .Columns.Select(c => c.Column.DbName).Should().Equal("legacy");
        Plan(engine, table, Request(Any("abc"), Field("table", "other"))).Should().BeNull("a table: term that does not name the table leaves it out");
        var named = Plan(engine, table, Request(Any("abc"), Field("table", "notes")))!;
        named.Parameters.Should().ContainSingle("the table's own name satisfies its clause; only the word is a condition");
        Plan(engine, table, Request(Any("abc"), Field("index", "ix"))).Should().BeNull("no row matches an index name");
        Plan(engine, table, Request(Any("abc")) with { Types = ["number"] }).Should().BeNull("only number columns, and abc is no number");
        Plan(engine, table, Request(Field("table", "notes"))).Should().BeNull("no word to look for");
    }

    [Fact]
    public async Task A_negated_word_must_be_in_no_text_column_null_counting_as_empty()
    {
        var plan = Plan(BifrostDbProvider.PostgreSql, await TableAsync("notes"), Request(Any("abc"), Not("draft")))!;
        plan.Sql.Should().Contain("NOT (COALESCE(LOWER(\"body\"), '') LIKE @c1 ESCAPE '\\' OR COALESCE(LOWER(\"legacy\"), '') LIKE @c1 ESCAPE '\\')");
        plan.Parameters.Should().Equal(new KeyValuePair<string, object>("@c0", "%abc%"), new KeyValuePair<string, object>("@c1", "%draft%"));
    }

    [Fact]
    public async Task An_exact_term_compares_whole_values_and_a_prefix_anchors_left_with_wildcards_escaped()
    {
        var table = await TableAsync("notes");
        var exact = Plan(BifrostDbProvider.MySql, table, Request(Any("Ab", "exact")))!;
        exact.Sql.Should().Contain("LOWER(`body`) = @c0");
        exact.Parameters.Single().Value.Should().Be("ab");
        var prefix = Plan(BifrostDbProvider.MySql, table, Request(Any("a_b%", "prefix")))!;
        prefix.Parameters.Single().Value.Should().Be(MySqlDialect.Instance.EscapeLikeValue("a_b%") + "%");
    }
}
