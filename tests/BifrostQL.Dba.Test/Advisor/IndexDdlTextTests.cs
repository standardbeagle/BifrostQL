using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Advisor;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Dba.Test.Advisor;

/// <summary>
/// The index DDL golden text (spec 3.3 DdlTextAudit, slice E): every renderer fed hostile catalog
/// names produces one statement whose only quote characters are the dialect's own, and SQL Server's
/// parses (ScriptDom) to exactly one CREATE INDEX with its INCLUDE list.
/// </summary>
public sealed class IndexDdlTextTests
{
    private const string Schema = "s]\"`x";
    private const string Table = "t;DROP TABLE x--";
    private const string Name = "ix_bad\"]`;";
    private static readonly DbaIndexKeyColumn[] Keys = [new("a]]b", false), new("c\nd", true)];
    private static readonly string[] Includes = ["e\"f`g"];

    [Fact]
    public void Sql_server_create_index_parses_to_one_create_index_with_its_include_list()
    {
        var sql = SqlServerIndexDdl.RenderCreate(SqlServerDialect.Instance, Schema, Table, Name, Keys, Includes, new DbaIndexFilter("a]]b", true), 100, "page", true);

        var statement = ParseOne(sql).Should().BeOfType<CreateIndexStatement>().Subject;
        statement.Name.Value.Should().Be(Name);
        statement.OnName.SchemaIdentifier.Value.Should().Be(Schema);
        statement.OnName.BaseIdentifier.Value.Should().Be(Table);
        statement.Columns.Select(c => c.Column.MultiPartIdentifier.Identifiers.Single().Value).Should().Equal("a]]b", "c\nd");
        statement.Columns.Select(c => c.SortOrder).Should().Equal(SortOrder.NotSpecified, SortOrder.Descending);
        statement.IncludeColumns.Select(c => c.MultiPartIdentifier.Identifiers.Single().Value).Should().Equal(Includes);
        statement.FilterPredicate.Should().NotBeNull();
        sql.Should().EndWith("WITH (FILLFACTOR = 100, DATA_COMPRESSION = PAGE, ONLINE = ON, SORT_IN_TEMPDB = ON)");
    }

    [Fact]
    public void Sql_server_drop_index_parses_to_one_drop_index()
    {
        var statement = ParseOne(SqlServerIndexDdl.RenderDrop(SqlServerDialect.Instance, Schema, Table, Name)).Should().BeOfType<DropIndexStatement>().Subject;
        statement.DropIndexClauses.Should().ContainSingle();
    }

    [Fact]
    public void Postgres_create_index_quotes_every_name_and_uses_include()
    {
        var sql = PostgresIndexDdl.RenderCreate(PostgresDialect.Instance, Schema, Table, Name, Keys, Includes, null, 100, concurrently: true, supportsInclude: true);

        Identifiers(sql, '"').Should().Equal(Name, Schema, Table, "a]]b", "c\nd", "e\"f`g");
        sql.Should().StartWith("CREATE INDEX CONCURRENTLY ").And.Contain(" DESC) INCLUDE (").And.EndWith(" WITH (fillfactor = 100)");
    }

    [Fact]
    public void Postgres_before_11_puts_the_covered_columns_in_the_key()
    {
        var sql = PostgresIndexDdl.RenderCreate(PostgresDialect.Instance, "public", "orders", "ix", [new("customer_id", false)], ["total"], null, null, false, supportsInclude: false);
        sql.Should().Be("""CREATE INDEX "ix" ON "public"."orders" ("customer_id", "total")""");
    }

    [Fact]
    public void Postgres_drop_is_concurrent_and_schema_qualified()
    {
        var sql = PostgresIndexDdl.RenderDrop(PostgresDialect.Instance, Schema, Name, concurrently: true);
        Identifiers(sql, '"').Should().Equal(Schema, Name);
        sql.Should().StartWith("DROP INDEX CONCURRENTLY ");
    }

    [Fact]
    public void MySql_add_index_is_an_online_alter_with_every_name_in_backticks()
    {
        var sql = MySqlIndexDdl.RenderCreate(MySqlDialect.Instance, Schema, Table, Name, [.. Keys, new("e\"f`g", false)]);
        Identifiers(sql, '`').Should().Equal(Schema, Table, Name, "a]]b", "c\nd", "e\"f`g");
        sql.Should().EndWith(", ALGORITHM=INPLACE, LOCK=NONE");
        Identifiers(MySqlIndexDdl.RenderDrop(MySqlDialect.Instance, Schema, Table, Name), '`').Should().Equal(Schema, Table, Name);
    }

    [Fact]
    public void Sqlite_create_index_qualifies_the_index_not_the_table()
    {
        var sql = SqliteIndexDdl.RenderCreate(SqliteDialect.Instance, "main", Table, Name, Keys, new DbaIndexFilter("c\nd", true));
        Identifiers(sql, '"').Should().Equal("main", Name, Table, "a]]b", "c\nd", "c\nd");
        sql.Should().EndWith(" IS NOT NULL");
        Identifiers(SqliteIndexDdl.RenderDrop(SqliteDialect.Instance, "main", Name), '"').Should().Equal("main", Name);
    }

    [Theory]
    [InlineData(BifrostDbProvider.SqlServer, 128)]
    [InlineData(BifrostDbProvider.PostgreSql, 63)]
    [InlineData(BifrostDbProvider.MySql, 64)]
    public void Generated_names_fit_the_engine_limit_with_a_hash_of_the_full_name(BifrostDbProvider engine, int limit)
    {
        var rules = IndexEngineRules.For(engine);
        var columns = Enumerable.Range(0, 30).Select(i => $"a_rather_long_column_name_{i}").ToArray();

        var name = rules.IndexName("order_lines", columns, ["x"]);
        var other = rules.IndexName("order_lines", columns.Reverse(), ["x"]);

        name.Length.Should().Be(limit);
        name.Should().MatchRegex("_[0-9a-f]{8}$");
        name.Should().NotBe(other);
        rules.IndexName("order_lines", columns, ["x"]).Should().Be(name);
    }

    [Fact]
    public void Generated_names_are_identifier_characters_and_short_names_are_untouched()
    {
        var rules = IndexEngineRules.For(BifrostDbProvider.Sqlite);
        rules.IndexName("Order Lines", ["Sku;--", "qty"]).Should().Be("ix_order_lines_sku_qty");
        rules.IndexName("orders", ["customer_id"], ["total"]).Should().Be("ix_orders_customer_id_cov");
        rules.IndexName("orders", Enumerable.Range(0, 200).Select(i => $"c{i}")).Length.Should().BeGreaterThan(128);
    }

    [Fact]
    public void Engine_limits_match_the_documented_numbers()
    {
        IndexEngineRules.For(BifrostDbProvider.SqlServer).Should().Match<IndexEngineRules>(r => r.MaxKeyBytes == 1700 && r.MaxKeyColumns == 32 && r.SupportsInclude && !r.ExtendedKeys);
        IndexEngineRules.For(BifrostDbProvider.MySql).Should().Match<IndexEngineRules>(r => r.MaxKeyBytes == 3072 && r.MaxKeyColumns == 16 && !r.SupportsInclude && r.ExtendedKeys);
        IndexEngineRules.For(BifrostDbProvider.PostgreSql, 10).SupportsInclude.Should().BeFalse();
        IndexEngineRules.For(BifrostDbProvider.PostgreSql, 16).SupportsInclude.Should().BeTrue();
        IndexEngineRules.For(BifrostDbProvider.Sqlite).Should().Match<IndexEngineRules>(r => r.MaxKeyBytes == null && r.ExtendedKeys && !r.SupportsInclude);
    }

    private static TSqlStatement ParseOne(string sql)
    {
        var parser = new TSql160Parser(true);
        var fragment = (TSqlScript)parser.Parse(new StringReader(sql), out var errors);
        errors.Should().BeEmpty();
        return fragment.Batches.Should().ContainSingle().Subject.Statements.Should().ContainSingle().Subject;
    }

    /// <summary>
    /// The identifiers quoted with <paramref name="quote"/> (a doubled quote is one character), in
    /// order; and outside them the text holds no quote character, no separator and no comment.
    /// </summary>
    private static List<string> Identifiers(string sql, char quote)
    {
        var names = new List<string>();
        var outside = new StringBuilder();
        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] != quote)
            {
                outside.Append(sql[i]);
                continue;
            }
            var name = new StringBuilder();
            i++;
            while (true)
            {
                i.Should().BeLessThan(sql.Length, "every quoted identifier is closed");
                if (sql[i] == quote)
                {
                    if (i + 1 < sql.Length && sql[i + 1] == quote)
                    {
                        name.Append(quote);
                        i += 2;
                        continue;
                    }
                    break;
                }
                name.Append(sql[i++]);
            }
            names.Add(name.ToString());
        }
        var rest = outside.ToString();
        rest.Should().NotContainAny(";", "--", "/*", "\n", "\"", "`", "[");
        return names;
    }
}
