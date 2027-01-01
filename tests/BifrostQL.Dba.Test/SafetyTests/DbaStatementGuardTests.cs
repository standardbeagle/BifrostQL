using BifrostQL.Core.Model;
using BifrostQL.Dba.Safety;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.SafetyTests;

/// <summary>
/// The C# statement splitter Explain uses (spec 3.3). The first group are the parity cases of
/// <c>frontend/src/lib/sql-statements.test.ts</c>, so console and server agree on what one
/// statement is; the second group are multi-statement attacks a single-statement guard must refuse.
/// </summary>
public sealed class DbaStatementGuardTests
{
    private const BifrostDbProvider Sqlite = BifrostDbProvider.Sqlite;

    [Theory]
    [InlineData("SELECT 1; SELECT 2; SELECT 3", "sqlite", new[] { "SELECT 1", "SELECT 2", "SELECT 3" })]
    [InlineData("UPDATE t SET note = 'a;b' WHERE id = 1", "sqlite", new[] { "UPDATE t SET note = 'a;b' WHERE id = 1" })]
    [InlineData("SELECT 1; -- keep this; comment\nSELECT 2", "sqlite", new[] { "SELECT 1", "SELECT 2" })]
    [InlineData("CREATE TABLE widget (id INTEGER PRIMARY KEY, name TEXT); DROP TABLE widget", "sqlite",
        new[] { "CREATE TABLE widget (id INTEGER PRIMARY KEY, name TEXT)", "DROP TABLE widget" })]
    [InlineData("SELECT 1;   \n  ", "sqlite", new[] { "SELECT 1" })]
    [InlineData("CREATE TRIGGER t AFTER INSERT ON a BEGIN UPDATE b SET x = 'a;b'; UPDATE c SET y = 2; END;\nSELECT 1", "sqlite",
        new[] { "CREATE TRIGGER t AFTER INSERT ON a BEGIN UPDATE b SET x = 'a;b'; UPDATE c SET y = 2; END", "SELECT 1" })]
    [InlineData("CREATE TRIGGER t AFTER INSERT ON a BEGIN UPDATE b SET x = CASE WHEN 1 THEN 2 ELSE 3 END; DELETE FROM c; END; SELECT 2", "sqlite",
        new[] { "CREATE TRIGGER t AFTER INSERT ON a BEGIN UPDATE b SET x = CASE WHEN 1 THEN 2 ELSE 3 END; DELETE FROM c; END", "SELECT 2" })]
    [InlineData("BEGIN TRANSACTION; INSERT INTO t VALUES (1); COMMIT; BEGIN; SELECT 1; END", "sqlite",
        new[] { "BEGIN TRANSACTION", "INSERT INTO t VALUES (1)", "COMMIT", "BEGIN", "SELECT 1", "END" })]
    [InlineData("CREATE PROCEDURE p() BEGIN IF 1 THEN SELECT 1; END IF; SELECT 2; END; SELECT 3", "mysql",
        new[] { "CREATE PROCEDURE p() BEGIN IF 1 THEN SELECT 1; END IF; SELECT 2; END", "SELECT 3" })]
    [InlineData("CREATE PROCEDURE p AS BEGIN SELECT 1; SELECT 2; END\nGO\nSELECT 3; SELECT 4", "sqlserver",
        new[] { "CREATE PROCEDURE p AS BEGIN SELECT 1; SELECT 2; END", "SELECT 3", "SELECT 4" })]
    [InlineData("CREATE OR ALTER PROCEDURE p AS SELECT 1; SELECT 2;\ngo\nSELECT 3", "sqlserver",
        new[] { "CREATE OR ALTER PROCEDURE p AS SELECT 1; SELECT 2", "SELECT 3" })]
    [InlineData("SELECT 'GO' AS go_col; SELECT 1", "sqlserver", new[] { "SELECT 'GO' AS go_col", "SELECT 1" })]
    [InlineData("CREATE FUNCTION f() RETURNS int AS $$ BEGIN RETURN 1; END; $$ LANGUAGE plpgsql; SELECT f()", "postgres",
        new[] { "CREATE FUNCTION f() RETURNS int AS $$ BEGIN RETURN 1; END; $$ LANGUAGE plpgsql", "SELECT f()" })]
    public void Splits_like_the_console(string sql, string provider, string[] expected)
    {
        DbaStatementGuard.Split(sql, Engine(provider)).Should().Equal(expected);
    }

    [Theory]
    [InlineData("BEGIN", "postgres", true)]
    [InlineData("BEGIN /* try it */ TRAN", "sqlserver", true)]
    [InlineData("START TRANSACTION READ ONLY", "mysql", true)]
    [InlineData("BEGIN TRAN UPDATE t SET a = 1 COMMIT", "sqlserver", null)]
    [InlineData("BEGIN TRY SELECT 1 END TRY BEGIN CATCH THROW END CATCH", "sqlserver", null)]
    [InlineData("COMMIT", "sqlite", false)]
    [InlineData("END", "postgres", false)]
    [InlineData("UPDATE t SET a = 'BEGIN'", "sqlite", null)]
    public void Tells_what_a_statement_does_to_the_transaction(string sql, string provider, bool? opens)
    {
        DbaStatementGuard.OpensTransaction(sql, Engine(provider)).Should().Be(opens);
    }

    [Theory]
    [InlineData("SELECT replace(a, 'x', 'y') FROM t", true)]
    [InlineData("WITH q AS (SELECT 1) SELECT * FROM q", true)]
    [InlineData("WITH q AS (DELETE FROM t RETURNING a) SELECT * FROM q", false)]
    [InlineData("INSERT INTO t VALUES (1) RETURNING a", false)]
    [InlineData("BEGIN", false)]
    public void Tells_a_statement_that_can_be_cancelled_partway(string sql, bool expected)
    {
        DbaStatementGuard.CanCancelPartway(sql, BifrostDbProvider.PostgreSql).Should().Be(expected);
    }

    [Theory]
    [InlineData("SELECT 1; DROP TABLE t", "sqlite")]
    [InlineData("SELECT 1; DROP TABLE t", "sqlserver")]
    [InlineData("SELECT $$;$$; DROP TABLE t", "postgres")]
    [InlineData("SELECT $tag$ ; $tag$; DELETE FROM t", "postgres")]
    [InlineData("SELECT 1 /* ; */ ; DELETE FROM t", "mysql")]
    [InlineData("SELECT 1 # comment ;\n; DELETE FROM t", "mysql")]
    [InlineData("SELECT 'it''s'; DELETE FROM t", "sqlite")]
    [InlineData("SELECT 'a\\'; DELETE FROM t; SELECT '", "sqlite")]
    [InlineData("SELECT [a;b]; DELETE FROM t", "sqlserver")]
    [InlineData("SELECT `a;b`; DELETE FROM t", "mysql")]
    [InlineData("SELECT 1\nGO\nDELETE FROM t", "sqlserver")]
    [InlineData("SELECT E'a\\';b'; DELETE FROM t", "postgres")]
    public void More_than_one_statement_is_refused(string sql, string provider)
    {
        var act = () => DbaStatementGuard.RequireSingle(sql, Engine(provider));
        act.Should().Throw<ArgumentException>().WithMessage(DbaStatementGuard.MoreThanOneMessage);
    }

    [Theory]
    [InlineData("SELECT 'a;b' FROM t;", "sqlite", "SELECT 'a;b' FROM t")]
    [InlineData("SELECT 1 -- ; DROP TABLE t", "sqlite", "SELECT 1 -- ; DROP TABLE t")]
    [InlineData("/* lead */ SELECT [x;y] FROM t", "sqlserver", "SELECT [x;y] FROM t")]
    [InlineData("SELECT 'a\\';b' FROM t", "mysql", "SELECT 'a\\';b' FROM t")]
    [InlineData("SELECT $1, $$;$$ FROM t", "postgres", "SELECT $1, $$;$$ FROM t")]
    [InlineData("SELECT /* a /* nested ; */ still */ 1", "postgres", "SELECT /* a /* nested ; */ still */ 1")]
    public void One_statement_passes_as_itself(string sql, string provider, string expected)
    {
        DbaStatementGuard.RequireSingle(sql, Engine(provider)).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ;  ; ")]
    [InlineData("-- only a comment")]
    public void Nothing_to_explain_is_refused(string sql)
    {
        var act = () => DbaStatementGuard.RequireSingle(sql, Sqlite);
        act.Should().Throw<ArgumentException>().WithMessage(DbaStatementGuard.EmptyMessage);
    }

    [Theory]
    [InlineData("SELECT * FROM orders WHERE id = 1", true)]
    [InlineData("WITH x AS (SELECT 1 AS a) SELECT a FROM x", true)]
    [InlineData("select 'update' from t", true)]
    [InlineData("SELECT \"delete\" FROM t", true)]
    [InlineData("UPDATE orders SET total = 0", false)]
    [InlineData("SELECT * INTO copy FROM orders", false)]
    [InlineData("SELECT * FROM orders FOR UPDATE", false)]
    [InlineData("WITH d AS (DELETE FROM t RETURNING *) SELECT * FROM d", false)]
    [InlineData("EXEC sp_who", false)]
    [InlineData("SELECT 1 -- harmless\n", true)]
    public void A_plain_read_is_told_from_a_write(string sql, bool plain)
    {
        DbaStatementGuard.IsPlainRead(sql, BifrostDbProvider.PostgreSql).Should().Be(plain);
    }

    private static BifrostDbProvider Engine(string provider) => provider switch
    {
        "sqlserver" => BifrostDbProvider.SqlServer,
        "postgres" => BifrostDbProvider.PostgreSql,
        "mysql" => BifrostDbProvider.MySql,
        _ => BifrostDbProvider.Sqlite,
    };
}
