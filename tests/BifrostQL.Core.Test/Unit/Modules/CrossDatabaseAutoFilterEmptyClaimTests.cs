using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.Testing;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

/// <summary>
/// An <c>auto-filter</c> array claim that is present but empty scopes the caller to no values.
/// It used to abort the request with <c>ACCESS_DENIED</c>, so a member who manages nobody could
/// not read even their own rows through a second mapping. It now compiles to a predicate that
/// matches nothing: <c>1 = 0</c>, never <c>IN ()</c>, which no dialect parses. A missing or
/// null claim still fails closed. Every fact runs on all four dialects, and the emitted SQL is
/// parsed by each engine's own grammar.
/// </summary>
public sealed class CrossDatabaseAutoFilterEmptyClaimTests
{
    public static IEnumerable<object[]> AllDialects => new[]
    {
        new object[] { SqlServerDialect.Instance, "dbo", SqlFlavor.SqlServer },
        new object[] { PostgresDialect.Instance, "public", SqlFlavor.Postgres },
        new object[] { MySqlDialect.Instance, "mydb", SqlFlavor.MySql },
        new object[] { SqliteDialect.Instance, "main", SqlFlavor.Sqlite },
    };

    private static IDbModel CreateModel(string schema)
        => DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema(schema)
                .WithPrimaryKey("Id")
                .WithColumn("org_id", "int")
                .WithColumn("Total", "decimal")
                .WithMetadata(MetadataKeys.Security.AutoFilter, "org_id:org_ids"))
            .Build();

    private static (string Sql, SqlParameterCollection Parameters) Read(
        IDbModel model, ISqlDialect dialect, IDictionary<string, object?> userContext)
    {
        var table = model.GetTableFromDbName("Orders");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(table)
            .WithColumns("Id", "Total")
            .Build();
        new QueryTransformerService(new FilterTransformersWrap { Transformers = new IFilterTransformer[] { new AutoFilterTransformer() } })
            .ApplyTransformers(query, model, userContext);
        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();
        query.AddSqlParameterized(model, dialect, sqls, parameters);
        return (sqls.Values.First().Sql, parameters);
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void EmptyArrayClaim_ReadCompilesToOneEqualsZero_AndParses(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = CreateModel(schema);

        var (sql, parameters) = Read(model, dialect, new Dictionary<string, object?> { ["org_ids"] = Array.Empty<object>() });

        sql.Should().Contain("WHERE 1 = 0 ", $"{flavor}: an empty claim matches no rows");
        sql.Should().NotContain(dialect.EscapeIdentifier("org_id") + " IN", $"{flavor}: never an IN over no values");
        parameters.Parameters.Should().BeEmpty($"{flavor}: an empty claim binds no value");
        SqlSyntax.AssertValid(sql, flavor, $"{flavor}: empty-claim read");
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void NonEmptyArrayClaim_ReadCompilesToIn_AndParses(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = CreateModel(schema);

        var (sql, parameters) = Read(model, dialect, new Dictionary<string, object?> { ["org_ids"] = new object[] { 1, 2 } });

        sql.Should().Contain(dialect.EscapeIdentifier("org_id") + " IN (", $"{flavor}: control, a populated claim is an IN");
        sql.Should().NotContain("1 = 0");
        parameters.Parameters.Select(p => p.Value).Should().Equal(1, 2);
        SqlSyntax.AssertValid(sql, flavor, $"{flavor}: populated-claim read");
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void EmptyArrayClaim_WritePredicateIsOneEqualsZero(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = CreateModel(schema);
        var table = model.GetTableFromDbName("Orders");

        var filter = AutoFilterTransformer.CallerFilter(model, table,
            new Dictionary<string, object?> { ["org_ids"] = new List<object?>() });
        var parameters = new SqlParameterCollection();
        var rendered = filter!.RenderForMutation(dialect, parameters);

        rendered.Sql.Should().Be("1 = 0", $"{flavor}: UPDATE and DELETE reach no row");
        rendered.Parameters.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void MissingClaim_StillFailsClosed(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = CreateModel(schema);

        var act = () => Read(model, dialect, new Dictionary<string, object?>());

        act.Should().Throw<BifrostExecutionError>($"{flavor}: an absent key is a missing identity")
            .Where(e => e.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            .WithMessage("*required but not found*");
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void NullClaim_StillFailsClosed(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = CreateModel(schema);

        var act = () => Read(model, dialect, new Dictionary<string, object?> { ["org_ids"] = null });

        act.Should().Throw<BifrostExecutionError>($"{flavor}: a null claim is a missing identity")
            .Where(e => e.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            .WithMessage("*cannot be null*");
    }
}
