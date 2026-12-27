using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using BifrostQL.Testing;
using Xunit;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// The SQL text every engine's dialect writes for the same questions: names, paging, LIKE patterns,
/// the new row's identity, operators. Each engine states its whole answer, so a change in one of them
/// shows as that line, and the engines can be read beside each other.
/// </summary>
public sealed class DialectContractTests
{
    // PostgreSQL, MySQL and SQLite. MySQL and SQLite reject an OFFSET without a LIMIT, so "no limit" with
    // an offset still writes one.
    private const string LimitOffset = """
        page.unsorted = SELECT * LIMIT 10
        page.empty-sort = SELECT * LIMIT 10
        page.one-column = SELECT * ORDER BY a ASC LIMIT 10
        page.two-columns = SELECT * ORDER BY a ASC, b DESC LIMIT 10 OFFSET 20
        page.null-offset = SELECT * LIMIT 10
        page.default-limit = SELECT * LIMIT 100
        page.no-limit = SELECT *
        page.no-limit-offset = SELECT * LIMIT 9223372036854775807 OFFSET 25
        page.large = SELECT * LIMIT 50 OFFSET 1000000

        """;

    // PostgreSQL and SQLite.
    private const string DoubleQuotesAndPipes = LimitOffset + """
        name.plain = "Users"
        name.spaces = "Table Name"
        name.signs = "Table-Name_123"
        name.reserved = "SELECT"
        name.empty = ""
        name.delimiters = "a]b""c`d"
        table.schema = "sales"."Orders"
        table.null-schema = "Orders"
        table.empty-schema = "Orders"
        table.blank-schema = "Orders"
        like.contains = '%' || @p0 || '%'
        like.starts = @p0 || '%'
        like.ends = '%' || @p0
        like.other-name = '%' || @searchTerm || '%'
        like.value = 100\%\_off \\ a[bc]
        like.clause = LIKE x ESCAPE '\'
        parameter = @

        """;

    private static readonly Dictionary<string, (ISqlDialect Dialect, string Expected)> Engines = new()
    {
        // The resolver appends the returning clause behind VALUES, where SQL Server's OUTPUT cannot stand:
        // null makes it select SCOPE_IDENTITY() instead. In LIKE, '[' opens a character class.
        ["SqlServer"] = (SqlServerDialect.Instance, """
            page.unsorted = SELECT * ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY
            page.empty-sort = SELECT * ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY
            page.one-column = SELECT * ORDER BY a ASC OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY
            page.two-columns = SELECT * ORDER BY a ASC, b DESC OFFSET 20 ROWS FETCH NEXT 10 ROWS ONLY
            page.null-offset = SELECT * ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY
            page.default-limit = SELECT * ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY
            page.no-limit = SELECT * ORDER BY (SELECT NULL) OFFSET 0 ROWS
            page.no-limit-offset = SELECT * ORDER BY (SELECT NULL) OFFSET 25 ROWS
            page.large = SELECT * ORDER BY (SELECT NULL) OFFSET 1000000 ROWS FETCH NEXT 50 ROWS ONLY
            name.plain = [Users]
            name.spaces = [Table Name]
            name.signs = [Table-Name_123]
            name.reserved = [SELECT]
            name.empty = []
            name.delimiters = [a]]b"c`d]
            table.schema = [sales].[Orders]
            table.null-schema = [Orders]
            table.empty-schema = [Orders]
            table.blank-schema = [Orders]
            like.contains = '%' + @p0 + '%'
            like.starts = @p0 + '%'
            like.ends = '%' + @p0
            like.other-name = '%' + @searchTerm + '%'
            like.value = 100\%\_off \\ a\[bc]
            like.clause = LIKE x ESCAPE '\'
            parameter = @
            identity.last = SCOPE_IDENTITY()
            identity.returning = null
            """),
        // RETURNING would need the key's name, and few tables call it "id": null makes the resolver
        // select lastval() instead.
        ["PostgreSql"] = (PostgresDialect.Instance, DoubleQuotesAndPipes + """
            identity.last = lastval()
            identity.returning = null
            """),
        ["Sqlite"] = (SqliteDialect.Instance, DoubleQuotesAndPipes + """
            identity.last = last_insert_rowid()
            identity.returning = VALUES (1) RETURNING rowid AS ID
            """),
        ["MySql"] = (MySqlDialect.Instance, LimitOffset + """
            name.plain = `Users`
            name.spaces = `Table Name`
            name.signs = `Table-Name_123`
            name.reserved = `SELECT`
            name.empty = ``
            name.delimiters = `a]b"c``d`
            table.schema = `sales`.`Orders`
            table.null-schema = `Orders`
            table.empty-schema = `Orders`
            table.blank-schema = `Orders`
            like.contains = CONCAT('%', @p0, '%')
            like.starts = CONCAT(@p0, '%')
            like.ends = CONCAT('%', @p0)
            like.other-name = CONCAT('%', @searchTerm, '%')
            like.value = 100\%\_off \\ a[bc]
            like.clause = LIKE x ESCAPE '\\'
            parameter = @
            identity.last = LAST_INSERT_ID()
            identity.returning = null
            """),
    };

    public static IEnumerable<object[]> EngineNames => Engines.Keys.Select(e => new object[] { e });

    [Fact]
    public void Every_shipped_dialect_is_checked() =>
        Assert.Equal(DialectFixtures.AllDialects.ToHashSet(), Engines.Values.Select(e => e.Dialect).ToHashSet());

    [Theory, MemberData(nameof(EngineNames))]
    public void A_dialect_writes_its_engines_sql(string engine)
    {
        var (d, expected) = Engines[engine];
        var facts = new Facts();
        void Page(string name, string[]? sort, int? offset, int? limit) =>
            facts.AddText("page." + name, "SELECT *" + d.Pagination(sort, offset, limit));

        Page("unsorted", null, 0, 10);
        Page("empty-sort", [], 0, 10);
        Page("one-column", ["a ASC"], 0, 10);
        Page("two-columns", ["a ASC", "b DESC"], 20, 10);
        Page("null-offset", null, null, 10);
        Page("default-limit", null, 0, null);
        Page("no-limit", null, 0, -1);
        Page("no-limit-offset", null, 25, -1);
        Page("large", null, 1000000, 50);

        facts.AddText("name.plain", d.EscapeIdentifier("Users"));
        facts.AddText("name.spaces", d.EscapeIdentifier("Table Name"));
        facts.AddText("name.signs", d.EscapeIdentifier("Table-Name_123"));
        facts.AddText("name.reserved", d.EscapeIdentifier("SELECT"));
        facts.AddText("name.empty", d.EscapeIdentifier(""));
        facts.AddText("name.delimiters", d.EscapeIdentifier("a]b\"c`d"));
        facts.AddText("table.schema", d.TableReference("sales", "Orders"));
        facts.AddText("table.null-schema", d.TableReference(null, "Orders"));
        facts.AddText("table.empty-schema", d.TableReference("", "Orders"));
        facts.AddText("table.blank-schema", d.TableReference("   ", "Orders"));

        facts.AddText("like.contains", d.LikePattern("@p0", LikePatternType.Contains));
        facts.AddText("like.starts", d.LikePattern("@p0", LikePatternType.StartsWith));
        facts.AddText("like.ends", d.LikePattern("@p0", LikePatternType.EndsWith));
        facts.AddText("like.other-name", d.LikePattern("@searchTerm", LikePatternType.Contains));
        facts.AddText("like.value", d.EscapeLikeValue(@"100%_off \ a[bc]"));
        facts.AddText("like.clause", "LIKE x" + d.LikeEscapeClause);

        facts.AddText("parameter", d.ParameterPrefix);
        facts.AddText("identity.last", d.LastInsertedIdentity);
        facts.AddText("identity.returning", d.ReturningIdentityClause is { } clause ? "VALUES (1)" + clause : "null");

        facts.Verify(expected);
    }

    // An empty operator is a join's plain equality. An unknown one, or one in capitals, is refused with a
    // code for the client: read as "=" it would match the wrong rows.
    [Theory, MemberData(nameof(EngineNames))]
    public void Operators_are_the_same_on_every_engine(string engine)
    {
        string[] operators = ["", "_eq", "_neq", "_lt", "_lte", "_gt", "_gte", "_contains", "_starts_with", "_ends_with", "_like",
            "_ncontains", "_nstarts_with", "_nends_with", "_nlike", "_in", "_nin", "_between", "_nbetween", "_unknown", "_EQ"];
        var facts = new Facts();
        foreach (var op in operators)
        {
            string sql;
            try { sql = Engines[engine].Dialect.GetOperator(op); }
            catch (BifrostExecutionError e) { sql = "refused " + e.ErrorCode; }
            facts.AddText(op.Length == 0 ? "empty" : op, sql);
        }

        facts.Verify("""
            empty = =
            _eq = =
            _neq = !=
            _lt = <
            _lte = <=
            _gt = >
            _gte = >=
            _contains = LIKE
            _starts_with = LIKE
            _ends_with = LIKE
            _like = LIKE
            _ncontains = NOT LIKE
            _nstarts_with = NOT LIKE
            _nends_with = NOT LIKE
            _nlike = NOT LIKE
            _in = IN
            _nin = NOT IN
            _between = BETWEEN
            _nbetween = NOT BETWEEN
            _unknown = refused INVALID_FILTER_OPERATOR
            _EQ = refused INVALID_FILTER_OPERATOR
            """);
    }
}
