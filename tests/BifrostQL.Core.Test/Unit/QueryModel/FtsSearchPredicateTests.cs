using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.QueryModel;

/// <summary>
/// FTS slice 2: per-dialect lowering of the table-scoped <c>_search</c> operator. Proves,
/// across all four dialects, that (a) the query TERMS are bound as SQL parameters (a
/// placeholder appears, the literal term does not), (b) only the validated FtsConfig
/// columns are referenced, (c) multi-term input is ANDed per the pinned semantic, and
/// (d) the generated SQL is syntactically valid for the target engine. A dialect that did
/// not override <c>SearchPredicate</c> would fail to compile (it is abstract on
/// <see cref="SqlDialectBase"/>), which is the "cannot silently inherit a non-searching
/// predicate" guarantee.
/// </summary>
public class FtsSearchPredicateTests
{
    private static IDbModel SearchableModel() =>
        DbModelTestFixture.Create()
            .WithTable("Articles", t => t
                .WithPrimaryKey("Id")
                .WithColumn("Title", "nvarchar")
                .WithColumn("Body", "text")
                .WithMetadata(MetadataKeys.Fts.Search, "Title,Body"))
            .Build();

    // The alias defaults to the table name, which is what every case below that does not
    // care about aliasing wants. Note that passing "Articles" makes a qualified reference
    // and a bare one INDISTINGUISHABLE in the emitted text — which is why the alias tests
    // further down pass a DIFFERENT alias.
    private static (string sql, IReadOnlyList<SqlParameterInfo> parameters) RenderSearch(
        ISqlDialect dialect, string search, string alias = "Articles")
    {
        var model = SearchableModel();
        var filter = TableFilter.FromObject(
            new Dictionary<string, object?> { { FilterOperators.Search, search } }, model.GetTableFromDbName("Articles"));
        var parameters = new SqlParameterCollection();
        var rendered = filter.RenderParts(model, dialect, parameters, alias);
        // A search node is predicate-only. The retired single-fragment render would
        // have surfaced a stray join in the combined text; returning only Where
        // must not let one slip past unobserved.
        rendered.Joins.Should().BeEmpty("a _search predicate never contributes a join");
        return (rendered.Where, rendered.Parameters.ToList());
    }

    public static IEnumerable<object[]> Dialects() => new[]
    {
        new object[] { SqlServerDialect.Instance, SqlFlavor.SqlServer },
        new object[] { PostgresDialect.Instance, SqlFlavor.Postgres },
        new object[] { MySqlDialect.Instance, SqlFlavor.MySql },
        new object[] { SqliteDialect.Instance, SqlFlavor.Sqlite },
    };

    [Theory]
    [MemberData(nameof(Dialects))]
    public void Search_BindsTermsAsParameters_NotLiterals(ISqlDialect dialect, SqlFlavor flavor)
    {
        // Act
        var (sql, parameters) = RenderSearch(dialect, "quick brown");

        // Assert: the user terms are bound values, never spliced into SQL text.
        sql.Should().Contain(dialect.ParameterPrefix, "the terms must be bound parameters");
        sql.Should().NotContain("quick");
        sql.Should().NotContain("brown");
        parameters.Should().HaveCount(2, "two terms -> two bound parameters");
        // The bound VALUES carry the (neutralized) term text.
        parameters.Select(p => p.Value?.ToString() ?? "")
            .Should().OnlyContain(v => v.Contains("quick") || v.Contains("brown"));
        _ = flavor;
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void Search_MultiTerm_IsAndedNotOred(ISqlDialect dialect, SqlFlavor flavor)
    {
        var (sql, _) = RenderSearch(dialect, "quick brown");

        // The pinned semantic: terms are conjunctive. The two per-term predicates are
        // joined by AND, never OR (an OR would widen the result set).
        // PostgreSQL ANDs the two tsqueries with && instead: a stopword parses to an empty
        // query, which && drops and a separate @@ answers with false.
        sql.Should().Contain(flavor == SqlFlavor.Postgres ? " && " : " AND ");
        sql.Should().NotContain(" OR ");
        _ = flavor;
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void Search_ReferencesOnlyConfiguredColumns(ISqlDialect dialect, SqlFlavor flavor)
    {
        var (sql, _) = RenderSearch(dialect, "quick");

        if (flavor == SqlFlavor.Sqlite)
        {
            // SQLite FTS5 indexes the columns in an external-content companion table named
            // after the base table (schema-derived, never client input); the predicate
            // references that table, not the columns directly.
            sql.Should().Contain("Articles_fts");
        }
        else
        {
            sql.Should().Contain("Title");
            sql.Should().Contain("Body");
        }
    }

    // SqlServer output is validated with Microsoft's ScriptDom and Postgres output with
    // SqlParserCS; both accept their engines' full-text syntax (CONTAINS, to_tsvector @@
    // tsquery). SqlParserCS does NOT model MySQL's `AGAINST(… IN BOOLEAN MODE)` modifier
    // nor SQLite's `MATCH` operator, so those two engines' full-text predicates cannot be
    // round-tripped through the harness — they are covered structurally below and, for
    // SQLite, behaviorally against a real FTS5 database in the Integration suite.
    public static IEnumerable<object[]> ParsableDialects() => new[]
    {
        new object[] { SqlServerDialect.Instance, SqlFlavor.SqlServer },
        new object[] { PostgresDialect.Instance, SqlFlavor.Postgres },
    };

    [Theory]
    [MemberData(nameof(ParsableDialects))]
    public void Search_GeneratesSyntacticallyValidSql(ISqlDialect dialect, SqlFlavor flavor)
    {
        var (sql, _) = RenderSearch(dialect, "quick brown");
        var tableRef = dialect.TableReference(null, "Articles");

        SqlSyntax.AssertValid($"SELECT * FROM {tableRef} WHERE {sql}", flavor,
            "the full-text predicate must be valid SQL for the engine");
    }

    [Fact]
    public void Search_MySql_EmitsBooleanModeMatchAgainst()
    {
        // Structural coverage for MySQL (the harness parser cannot model IN BOOLEAN MODE):
        // MATCH over the configured columns, boolean mode (so SQL-level AND honors the
        // pinned multi-term semantic), one bound parameter per term. The columns are
        // alias-qualified — this case's alias is the table name, and it previously pinned
        // the UNQUALIFIED shape, which is what let three dialects drop the alias entirely.
        var (sql, parameters) = RenderSearch(MySqlDialect.Instance, "quick brown");
        sql.Should().Contain("MATCH(`Articles`.`Title`, `Articles`.`Body`) AGAINST(@p0 IN BOOLEAN MODE)");
        sql.Should().Contain("AGAINST(@p1 IN BOOLEAN MODE)");
        parameters.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("the fox", 0)]
    [InlineData("fox THE", 1)]
    [InlineData("\"of the\" fox", 0)]
    public void Search_MySql_StopwordBesideASearchableTerm_IsOptional(string search, int stopword)
    {
        var (sql, parameters) = RenderSearch(MySqlDialect.Instance, search);

        string Match(int p) => $"MATCH(`Articles`.`Title`, `Articles`.`Body`) AGAINST(@p{p} IN BOOLEAN MODE)";
        var optional = $"({Match(stopword)} OR (@@innodb_ft_enable_stopword = 1 AND " +
            "COALESCE(@@innodb_ft_server_stopword_table, '') = '' AND COALESCE(@@innodb_ft_user_stopword_table, '') = ''))";
        sql.Should().Be(stopword == 0
            ? $"({optional} AND {Match(1)})"
            : $"({Match(0)} AND {optional})");
        parameters.Should().HaveCount(2, "the stopword is still searched for, and still bound");
    }

    [Theory]
    [InlineData("the")]
    [InlineData("the of")]
    [InlineData("& fox")]
    public void Search_MySql_NoTermIsOptional_WithoutASearchableTermOrAStopword(string search)
    {
        // With every term optional the search would match the whole table.
        var (sql, _) = RenderSearch(MySqlDialect.Instance, search);

        sql.Should().NotContain(" OR ");
    }

    [Fact]
    public void Search_Sqlite_EmitsFts5MatchCorrelatedByKey()
    {
        // Structural coverage for SQLite (the harness parser cannot model the MATCH
        // operator): each term correlates the base-table key against an FTS5 rowid MATCH
        // subquery over the <table>_fts companion index, ANDed across terms.
        var (sql, parameters) = RenderSearch(SqliteDialect.Instance, "quick brown");
        sql.Should().Contain("\"Articles\".\"Id\" IN (SELECT \"rowid\" FROM \"Articles_fts\" WHERE \"Articles_fts\" MATCH @p0)");
        sql.Should().Contain("MATCH @p1)");
        parameters.Should().HaveCount(2);
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void Search_PredicateIsParenthesized(ISqlDialect dialect, SqlFlavor flavor)
    {
        // The whole search predicate is wrapped so it can never bind more loosely than a
        // security filter ANDed with it.
        var (sql, _) = RenderSearch(dialect, "quick brown");
        sql.Should().StartWith("(").And.EndWith(")");
        _ = flavor;
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void Search_EmptyQuery_AddsNoPredicate(ISqlDialect dialect, SqlFlavor flavor)
    {
        // An empty/whitespace search must not constrain (or open) the query — it
        // contributes no predicate at all.
        var (sql, parameters) = RenderSearch(dialect, "   ");
        sql.Should().BeEmpty();
        parameters.Should().BeEmpty();
        _ = flavor;
    }

    [Fact]
    public void Search_Sqlite_CompositePrimaryKey_FailsClosedWithActionableError()
    {
        // FTS5 external-content correlates on a single integer rowid, so a composite PK
        // cannot be searched — fail closed with a clear prerequisite message.
        var model = DbModelTestFixture.Create()
            .WithTable("Rollup", t => t
                .WithColumn("TenantId", "int", isPrimaryKey: true)
                .WithColumn("Sku", "nvarchar", isPrimaryKey: true)
                .WithColumn("Notes", "nvarchar")
                .WithMetadata(MetadataKeys.Fts.Search, "Notes"))
            .Build();
        var filter = TableFilter.FromObject(
            new Dictionary<string, object?> { { FilterOperators.Search, "widget" } }, model.GetTableFromDbName("Rollup"));
        var parameters = new SqlParameterCollection();

        var act = () => filter.RenderParts(model, SqliteDialect.Instance, parameters, "Rollup");

        act.Should().Throw<BifrostExecutionError>().WithMessage("*single-column primary key*");
    }

    // ---- table-alias qualification -------------------------------------------------
    //
    // A _search predicate is not always rendered into a single-table SELECT: it can land
    // in a relationship sub-query, a self-join, or beside another table exposing the same
    // column names. Every dialect must therefore qualify its column references with the
    // alias it was given. The fixture above defaults the alias to the TABLE NAME, which
    // makes a qualified and an unqualified reference render identically — so these cases
    // pass a distinct alias, which is the only way the difference is observable.

    [Theory]
    [MemberData(nameof(Dialects))]
    public void Search_QualifiesEveryColumnReferenceWithTheGivenAlias(ISqlDialect dialect, SqlFlavor flavor)
    {
        var (sql, _) = RenderSearch(dialect, "quick", alias: "j0");

        var qualified = $"{dialect.EscapeIdentifier("j0")}.";
        sql.Should().Contain(qualified,
            "the search predicate must reference the aliased table, not a bare column name");

        // No column of the searchable set may appear unqualified. Checked per column so a
        // dialect that qualifies one reference and not another cannot pass.
        foreach (var column in SearchableColumnReferences(dialect, flavor))
        {
            sql.Replace(qualified + column, "").Should().NotContain(column,
                $"every reference to {column} must carry the alias");
        }
        _ = flavor;
    }

    [Theory]
    [MemberData(nameof(ParsableDialects))]
    public void Search_WithDistinctAlias_GeneratesSyntacticallyValidSql(ISqlDialect dialect, SqlFlavor flavor)
    {
        var (sql, _) = RenderSearch(dialect, "quick brown", alias: "j0");
        var tableRef = dialect.TableReference(null, "Articles");

        SqlSyntax.AssertValid(
            $"SELECT * FROM {tableRef} AS {dialect.EscapeIdentifier("j0")} WHERE {sql}", flavor,
            "the aliased full-text predicate must be valid SQL for the engine");
    }

    /// <summary>
    /// The identifiers each dialect's predicate must qualify: the searchable columns for
    /// the three that reference them directly, and the correlating key column for SQLite
    /// (whose predicate references the companion FTS5 table instead).
    /// </summary>
    private static IEnumerable<string> SearchableColumnReferences(ISqlDialect dialect, SqlFlavor flavor)
        => (flavor == SqlFlavor.Sqlite ? new[] { "Id" } : new[] { "Title", "Body" })
            .Select(dialect.EscapeIdentifier);

    [Fact]
    public void Search_Postgres_PhraseUsesPhraseToTsquery()
    {
        // A double-quoted run is a contiguous phrase: Postgres must use phraseto_tsquery
        // (adjacent) rather than plainto_tsquery (bag of words).
        var (sql, _) = RenderSearch(PostgresDialect.Instance, "\"lazy dog\"");
        sql.Should().Contain("phraseto_tsquery");
        sql.Should().NotContain("plainto_tsquery");
    }

    [Fact]
    public void Search_Postgres_LanguageIsARegconfigConstant_NotABoundParameter()
    {
        // Regression: the language was bound (@p0::regconfig). A GIN index built on
        // to_tsvector('english', ...) matches only a constant configuration, so every
        // _search with search-language set scanned the whole table.
        var model = DbModelTestFixture.Create()
            .WithTable("Articles", t => t
                .WithPrimaryKey("Id")
                .WithColumn("Title", "text")
                .WithColumn("Body", "text")
                .WithMetadata(MetadataKeys.Fts.Search, "Title,Body")
                .WithMetadata(MetadataKeys.Fts.SearchLanguage, "english"))
            .Build();
        var filter = TableFilter.FromObject(
            new Dictionary<string, object?> { { FilterOperators.Search, "lazy \"brown dog\"" } },
            model.GetTableFromDbName("Articles"));
        var parameters = new SqlParameterCollection();

        var rendered = filter.RenderParts(model, PostgresDialect.Instance, parameters, "Articles");

        const string tsvector =
            "(to_tsvector('english'::regconfig, coalesce(\"Articles\".\"Title\", '') || ' ' || coalesce(\"Articles\".\"Body\", '')))";
        rendered.Where.Should().Be(
            $"({tsvector} @@ (plainto_tsquery('english'::regconfig, @p0) && phraseto_tsquery('english'::regconfig, @p1)) AND " +
            "(numnode(phraseto_tsquery('english'::regconfig, @p1)) = 0" +
            " OR to_tsvector('english'::regconfig, coalesce(\"Articles\".\"Title\", '')) @@ phraseto_tsquery('english'::regconfig, @p1)" +
            " OR to_tsvector('english'::regconfig, coalesce(\"Articles\".\"Body\", '')) @@ phraseto_tsquery('english'::regconfig, @p1)))");
        rendered.Parameters.Select(p => p.Value).Should().Equal(new object[] { "lazy", "brown dog" },
            "only the terms are bound; the configuration is not a parameter");
    }

    [Fact]
    public void Search_Postgres_WordUsesPlainToTsquery()
    {
        var (sql, _) = RenderSearch(PostgresDialect.Instance, "lazy dog");
        sql.Should().Contain("plainto_tsquery");
        sql.Should().NotContain("phraseto_tsquery");
    }
}
