using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.DataTools;
using BifrostQL.Dba.DataTools.ColumnSearch;
using BifrostQL.Dba.DataTools.Finders.ProfileSql;
using BifrostQL.Dba.DataTools.ViewDiff;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.UI.NativeBridge;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Dba.Test.DataTools;

/// <summary>
/// The data tools' pure parts (spec "G tests", unit): the type-family map, the finders' SQL with
/// hostile model names, the column-search command text (the term only ever a parameter), the
/// diff reasons, and the nameless 400 for a column outside the table.
/// </summary>
public sealed class DataToolsUnitTests
{
    // ---- a small model with hostile names, loaded the way the desktop loads one ---------------

    private const string HostileParent = "pa]r\"en't";
    private const string HostileChild = "ch]i\"ld't";
    private const string HostileColumn = "va]l\"ue't";

    internal static async Task<IDbModel> SqliteModelAsync(IEnumerable<string> statements, IReadOnlyCollection<string>? rules = null)
    {
        var file = Path.Combine(Path.GetTempPath(), $"bifrost-dt-unit-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString;
        try
        {
            await using (var conn = new SqliteConnection(cs))
            {
                await conn.OpenAsync();
                foreach (var sql in statements)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    await cmd.ExecuteNonQueryAsync();
                }
            }
            var loader = new DbModelLoader(DbConnFactoryResolver.Create(cs, BifrostDbProvider.Sqlite), new MetadataLoader(rules ?? []));
            var read = await loader.ReadAsync();
            return loader.BuildModel(read, new MetadataLoader(rules ?? []));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    private static string Q(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static Task<IDbModel> HostileModelAsync() => SqliteModelAsync(
    [
        $"CREATE TABLE {Q(HostileParent)} (id INTEGER NOT NULL PRIMARY KEY, {Q(HostileColumn)} TEXT)",
        $"CREATE TABLE {Q(HostileChild)} (id INTEGER NOT NULL PRIMARY KEY, parent_id INTEGER REFERENCES {Q(HostileParent)}(id), {Q(HostileColumn)} TEXT)",
    ]);

    public static IEnumerable<object[]> Dialects() =>
    [
        [new SqlServerFinderDialect(SqlServerDialect.Instance)],
        [new PostgresFinderDialect(PostgresDialect.Instance)],
        [new MySqlFinderDialect(MySqlDialect.Instance)],
        [new SqliteFinderDialect(SqliteDialect.Instance)],
    ];

    internal static void ShouldBeOneTSqlStatement(string sql)
    {
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var script = (TSqlScript)parser.Parse(new StringReader(sql), out var errors);
        errors.Should().BeEmpty(sql);
        script.Batches.Should().ContainSingle();
        script.Batches[0].Statements.Should().ContainSingle(sql);
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public async Task Finder_sql_quotes_every_hostile_model_name_with_the_engine_dialect(FinderDialect d)
    {
        var model = await HostileModelAsync();
        var child = model.Tables.Single(t => t.DbName == HostileChild);
        var link = child.SingleLinks.Values.Single(l => l.ParentTable.DbName == HostileParent);
        var value = child.Columns.Single(c => c.DbName == HostileColumn);
        var key = child.Columns.Single(c => c.DbName == "id");

        var childRef = d.Sql.TableReference(child.TableSchema, HostileChild);
        var parentRef = d.Sql.TableReference(child.TableSchema, HostileParent);
        var valueRef = "t." + d.Sql.EscapeIdentifier(HostileColumn);

        var orphans = FinderSql.Orphans(d, link, 51);
        orphans.Should().StartWith($"SELECT c.{d.Sql.EscapeIdentifier("parent_id")}, ");
        orphans.Should().Contain($" FROM {childRef} c LEFT JOIN {parentRef} p ON p.{d.Sql.EscapeIdentifier("id")} = c.{d.Sql.EscapeIdentifier("parent_id")} WHERE ");

        var groups = FinderSql.DuplicateGroups(d, child, [value], nullsEqual: false, 51);
        groups.Should().StartWith($"SELECT {valueRef}, ");
        groups.Should().Contain($" FROM {childRef} t WHERE {valueRef} IS NOT NULL GROUP BY {valueRef} HAVING ");

        var samples = FinderSql.DuplicateSamples(d, child, [value], [key], nullsEqual: true, 51, 5);
        samples.Should().StartWith("WITH g AS (SELECT ");
        samples.Should().EndWith($"WHERE s.{d.Sql.EscapeIdentifier("rn")} <= 5 ORDER BY s.{d.Sql.EscapeIdentifier("g0")}, s.{d.Sql.EscapeIdentifier("k0")}");

        if (d.Sql is SqlServerDialect)
        {
            foreach (var sql in new[] { orphans, groups, samples, FinderSql.RowCount(d, child) })
                ShouldBeOneTSqlStatement(sql);
            // The parser reads the hostile name back as exactly one identifier: quoting held.
            var parsed = (TSqlScript)new TSql160Parser(true).Parse(new StringReader(groups), out _);
            var select = (SelectStatement)parsed.Batches[0].Statements[0];
            var from = (NamedTableReference)((QuerySpecification)select.QueryExpression).FromClause.TableReferences[0];
            from.SchemaObject.BaseIdentifier.Value.Should().Be(HostileChild);
        }
    }

    [Fact]
    public async Task Orphans_join_a_composite_link_on_every_key_column()
    {
        var model = await SqliteModelAsync(
        [
            "CREATE TABLE orders (region TEXT NOT NULL, no INTEGER NOT NULL, PRIMARY KEY (region, no))",
            "CREATE TABLE lines (id INTEGER PRIMARY KEY, order_region TEXT, order_no INTEGER, FOREIGN KEY (order_region, order_no) REFERENCES orders(region, no))",
        ]);
        var link = model.Tables.Single(t => t.DbName == "lines").SingleLinks.Values.Single(l => l.ParentTable.DbName == "orders");
        var d = new SqliteFinderDialect(SqliteDialect.Instance);

        var sql = FinderSql.Orphans(d, link, 11);

        sql.Should().Contain("ON p.\"region\" = c.\"order_region\" AND p.\"no\" = c.\"order_no\" WHERE c.\"order_region\" IS NOT NULL AND c.\"order_no\" IS NOT NULL AND p.\"region\" IS NULL AND p.\"no\" IS NULL GROUP BY c.\"order_region\", c.\"order_no\"");
    }

    // ---- type families ---------------------------------------------------------------------

    [Theory]
    [InlineData(BifrostDbProvider.SqlServer, "NVARCHAR(200)", "text")]
    [InlineData(BifrostDbProvider.SqlServer, "varbinary(max)", "binary")]
    [InlineData(BifrostDbProvider.SqlServer, "uniqueidentifier", "uuid")]
    [InlineData(BifrostDbProvider.SqlServer, "bit", "bool")]
    [InlineData(BifrostDbProvider.SqlServer, "datetime2(7)", "date")]
    [InlineData(BifrostDbProvider.SqlServer, "geography", "other")]
    [InlineData(BifrostDbProvider.PostgreSql, "int8", "number")]
    [InlineData(BifrostDbProvider.PostgreSql, "jsonb", "json")]
    [InlineData(BifrostDbProvider.PostgreSql, "bytea", "binary")]
    [InlineData(BifrostDbProvider.PostgreSql, "timestamptz", "date")]
    // information_schema spellings, which the model carries on Postgres (the profile reads them).
    [InlineData(BifrostDbProvider.PostgreSql, "character varying", "text")]
    [InlineData(BifrostDbProvider.PostgreSql, "character varying(100)", "text")]
    [InlineData(BifrostDbProvider.PostgreSql, "integer", "number")]
    [InlineData(BifrostDbProvider.PostgreSql, "double precision", "number")]
    [InlineData(BifrostDbProvider.PostgreSql, "timestamp without time zone", "date")]
    [InlineData(BifrostDbProvider.PostgreSql, "boolean", "bool")]
    [InlineData(BifrostDbProvider.MySql, "longblob", "binary")]
    [InlineData(BifrostDbProvider.MySql, "enum", "text")]
    [InlineData(BifrostDbProvider.MySql, "char(36)", "text")]
    [InlineData(BifrostDbProvider.Sqlite, "BLOB", "binary")]
    [InlineData(BifrostDbProvider.Sqlite, "", "binary")]
    [InlineData(BifrostDbProvider.Sqlite, "VARCHAR(20)", "text")]
    [InlineData(BifrostDbProvider.Sqlite, "BIGINT", "number")]
    [InlineData(BifrostDbProvider.Sqlite, "DATETIME", "date")]
    [InlineData(BifrostDbProvider.Sqlite, "BOOLEAN", "bool")]
    [InlineData(BifrostDbProvider.Sqlite, "NUMERIC(10,2)", "number")]
    public void Type_family_map(BifrostDbProvider engine, string type, string family) =>
        TypeFamilies.FamilyOf(engine, type).Should().Be(family);

    [Fact]
    public void Every_server_family_name_maps_back_to_its_family_and_no_name_is_in_two()
    {
        foreach (var engine in new[] { BifrostDbProvider.SqlServer, BifrostDbProvider.PostgreSql, BifrostDbProvider.MySql })
        {
            var all = TypeFamilies.AllNames(engine);
            all.Should().OnlyHaveUniqueItems($"{engine} gives each type name one family");
            foreach (var family in new[] { "text", "number", "date", "binary", "bool", "json", "uuid" })
                foreach (var name in TypeFamilies.NamesOf(engine, family))
                    TypeFamilies.FamilyOf(engine, name).Should().Be(family, $"{engine} {name}");
        }
    }

    // ---- column search: the term is only ever a parameter ----------------------------------

    public static IEnumerable<object[]> Engines() =>
    [
        [BifrostDbProvider.SqlServer], [BifrostDbProvider.PostgreSql], [BifrostDbProvider.MySql], [BifrostDbProvider.Sqlite],
    ];

    private static (string Sql, Dictionary<string, object?> Params) Search(BifrostDbProvider engine, DbaColumnSearchRequest request)
    {
        var provider = DbaProviders.For(engine);
        var core = (ColumnSearchCore)provider.ColumnSearch;
        var parameters = new Dictionary<string, object?>();
        var sql = core.BuildSql(engine, provider.Dialect, request, (name, value) => parameters.Add(name, value));
        return (sql, parameters);
    }

    [Trait("Category", "Fuzz")]
    [Theory]
    [InlineData(1), InlineData(7), InlineData(42), InlineData(1337), InlineData(20261209)]
    public void A_random_search_term_reaches_only_the_parameters(int seed)
    {
        var random = new Random(seed);
        const string alphabet = "abcXYZ019_%'\"[]`;-/*\\ é中\u0000\t";
        foreach (var engine in new[] { BifrostDbProvider.SqlServer, BifrostDbProvider.PostgreSql, BifrostDbProvider.MySql, BifrostDbProvider.Sqlite })
        {
            for (var i = 0; i < 40; i++)
            {
                var term = "zq" + new string(Enumerable.Range(0, random.Next(1, 24)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
                foreach (var match in new[] { "contains", "prefix", "exact" })
                {
                    var schema = "s" + term;
                    var (sql, parameters) = Search(engine, new DbaColumnSearchRequest(term, match, new HashSet<string> { "text", "other" }, schema, true, 50));
                    sql.Should().NotContain("zq", "the term never enters the command text");
                    parameters["@term"].Should().BeOfType<string>().Which.Should().Contain("zq");
                    parameters["@schema"].Should().Be(schema);
                    if (engine == BifrostDbProvider.SqlServer)
                        ShouldBeOneTSqlStatement(sql);
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void Column_search_windows_limit_plus_one_and_escapes_like_wildcards_in_the_parameter(BifrostDbProvider engine)
    {
        var (sql, parameters) = Search(engine, new DbaColumnSearchRequest("a_b%", "prefix", new HashSet<string>(), null, true, 25));
        var dialect = DbaProviders.For(engine).Dialect;
        parameters["@term"].Should().Be(dialect.EscapeLikeValue("a_b%") + "%");
        if (engine != BifrostDbProvider.Sqlite)
            sql.Should().Contain("26", "the window is limit + 1, the truncation sentinel");
    }

    [Fact]
    public void A_family_the_engine_has_no_type_for_matches_nothing()
    {
        var (sql, _) = Search(BifrostDbProvider.MySql, new DbaColumnSearchRequest("id", "contains", new HashSet<string> { "uuid" }, null, true, 25));
        sql.Should().Contain(" AND 1 = 0");
    }

    // ---- diff reasons ----------------------------------------------------------------------

    private static Task<IDbModel> DiffModelAsync() => SqliteModelAsync(
    [
        "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, secret TEXT, deleted_at TEXT)",
        "CREATE TABLE tenant_docs (id INTEGER PRIMARY KEY, tenant_id INTEGER, title TEXT)",
        "CREATE TABLE plain (id INTEGER PRIMARY KEY, label_less TEXT)",
    ], DataToolsSeed.Rules);

    [Fact]
    public async Task A_column_whose_api_name_differs_only_in_case_is_not_renamed()
    {
        // H-18: "Renamed in API" sat on every PascalCase column.
        var model = await SqliteModelAsync(["CREATE TABLE \"Orders\" (\"OrderId\" INTEGER PRIMARY KEY, \"CustomerId\" INTEGER, \"sale-price\" REAL)"], []);
        var orders = model.GetTableFromDbName("main", "Orders");

        var customer = DiffReasoner.ColumnReason(orders, orders.Columns.Single(c => c.DbName == "CustomerId"));
        customer.Api!.GraphQlName.Should().NotBe("CustomerId", "the fixture needs an API name that differs from the column");
        customer.Api.GraphQlName.Should().BeEquivalentTo("CustomerId", "and differs only in case");
        customer.Reason.Should().BeNull();

        // Control: a real rename (a character GraphQL cannot carry) still says so.
        var price = DiffReasoner.ColumnReason(orders, orders.Columns.Single(c => c.DbName == "sale-price"));
        price.Reason.Should().Be("renamed");
    }

    [Fact]
    public async Task Diff_reasons_name_the_rule_that_hides_a_row_or_a_column()
    {
        var model = await DiffModelAsync();
        var notes = model.GetTableFromDbName("main", "notes");
        var docs = model.GetTableFromDbName("main", "tenant_docs");
        var plain = model.GetTableFromDbName("main", "plain");

        DiffReasoner.RowReason(notes, new Dictionary<string, object?> { ["deleted_at"] = "2026-12-01" }).Should().Be("soft-deleted");
        DiffReasoner.RowReason(notes, new Dictionary<string, object?> { ["deleted_at"] = null }).Should().Be("unknown", "a live row is not soft-deleted");
        DiffReasoner.RowReason(docs, new Dictionary<string, object?>()).Should().Be("tenant-filter");
        DiffReasoner.RowReason(plain, new Dictionary<string, object?>()).Should().Be("unknown");

        DiffReasoner.ColumnReason(notes, notes.Columns.Single(c => c.DbName == "secret")).Reason.Should().Be("hidden");
        var body = DiffReasoner.ColumnReason(notes, notes.Columns.Single(c => c.DbName == "body"));
        body.Reason.Should().Be("label");
        body.Api!.Label.Should().Be("Note text");
        DiffReasoner.ColumnReason(plain, plain.Columns.Single(c => c.DbName == "label_less")).Reason.Should().BeNull();
        DiffReasoner.ColumnReason(null, plain.Columns.First()).Reason.Should().Be("hidden", "a table the API does not serve hides every column");

        DiffReasoner.AppliedRules(model, docs).Should().ContainSingle(r => r.Key == MetadataKeys.Security.TenantFilter)
            .Which.Effect.Should().Be(DiffReasoner.TenantRefusalEffect);
        DiffReasoner.AppliedRules(model, notes).Select(r => r.Key).Should().Contain([MetadataKeys.SoftDelete.Column, MetadataKeys.Ui.Visibility]);
        DiffReasoner.AppliedRules(model, plain).Should().BeEmpty();
    }

    [Fact]
    public async Task View_diff_raw_sql_reads_every_column_in_key_order_without_a_filter()
    {
        var model = await DiffModelAsync();
        var notes = model.GetTableFromDbName("main", "notes");
        var columns = notes.Columns.OrderBy(c => c.OrdinalPosition).ToList();

        var sql = ViewDiffService.RawSql(SqliteDialect.Instance, notes, columns, notes.KeyColumns.ToList(), 200, 101);

        sql.Should().Be("SELECT \"id\", \"body\", \"secret\", \"deleted_at\" FROM \"main\".\"notes\"" + SqliteDialect.Instance.Pagination(["\"id\""], 200, 101));
    }

    [Fact]
    public void Two_reads_of_one_cell_compare_by_value_not_by_type_or_display_text()
    {
        DataValues.SameValue(1L, true).Should().BeTrue("SQLite stores the boolean the API serves as 1");
        DataValues.SameValue(0, false).Should().BeTrue();
        DataValues.SameValue(1.50m, 1.5d).Should().BeTrue();
        DataValues.SameValue(null, DBNull.Value).Should().BeTrue();
        DataValues.SameValue(null, "").Should().BeFalse();
        DataValues.SameValue(new byte[] { 1, 2 }, new byte[] { 1, 2 }).Should().BeTrue();
        var longText = new string('x', DataValues.MaxText + 10);
        DataValues.SameValue(longText, longText[..^1] + "y").Should().BeFalse("values that differ past the display cut still differ");
        DataValues.Text(longText).Should().Be(DataValues.Text(longText[..^1] + "y"), "control: the display text alone cannot tell them apart");
    }

    // ---- the nameless 400 ------------------------------------------------------------------

    [Fact]
    public async Task A_column_or_table_outside_the_model_is_refused_without_its_name()
    {
        var model = await DiffModelAsync();
        var notes = model.GetTableFromDbName("main", "notes");

        var column = () => DataToolsBridgeHandlers.ResolveColumns(notes, ["body", "no_such_col"], "dba-find-duplicates");
        column.Should().Throw<BifrostExecutionError>()
            .Which.Message.Should().Be(DataToolsBridgeHandlers.ColumnNotFoundMessage).And.NotContain("no_such_col");

        var table = () => DataToolsBridgeHandlers.ResolveTable(model, "main", "no_such_table", "dba-view-diff");
        table.Should().Throw<BifrostExecutionError>()
            .Which.Message.Should().Be(DataToolsBridgeHandlers.TableNotFoundMessage).And.NotContain("no_such_table");

        // Control: the same lookups succeed for names the model holds, hidden ones included.
        DataToolsBridgeHandlers.ResolveColumns(notes, ["body", "secret"], "k").Select(c => c.DbName).Should().Equal("body", "secret");
    }

    // ---- wire values ----------------------------------------------------------------------

    [Theory]
    [InlineData(1L)]
    [InlineData(9_007_199_254_740_992L)]
    [InlineData(-9_007_199_254_740_992L)]
    public void A_long_at_or_inside_two_to_the_53_stays_a_number(long value) =>
        DataValues.ToWire(value).Should().Be(value);

    [Theory]
    [InlineData(9_007_199_254_740_993L)]
    [InlineData(-9_007_199_254_740_993L)]
    [InlineData(long.MaxValue)]
    public void A_long_past_two_to_the_53_travels_as_its_exact_text(long value)
    {
        // A bigint key past 2^53 as a JSON number came back one off: the grid then filtered on
        // another key (DataIssues "Open rows", the search's "Open row").
        DataValues.ToWire(value).Should().Be(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
