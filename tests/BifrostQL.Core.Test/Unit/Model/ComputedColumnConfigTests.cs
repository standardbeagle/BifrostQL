using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// What is wrong with a table's computed columns is refused at model load, under the metadata key
/// that declares the column.
/// </summary>
public sealed class ComputedColumnConfigTests
{
    [Fact]
    public void Validate_ExpressionWithAnUnknownColumn_IsReportedUnderComputedExpr()
    {
        Problems((MetadataKeys.Computed.Expression, "x:String:UPPER(nope)")).Should().Equal(
            "  dbo.Orders [computed-expr]: 'nope' - computed column 'x' references a column that does not exist");
    }

    [Fact]
    public void Validate_ExpressionThatDoesNotParse_IsReportedUnderComputedExpr()
    {
        Problems((MetadataKeys.Computed.Expression, "x:Float:Total * 2")).Should().Equal(
            "  dbo.Orders [computed-expr]: 'x:Float:Total * 2' - Computed expression contains an unsupported character '*'.");
    }

    /// <summary>
    /// Every key is parsed by itself: a bad expression neither takes another key's name nor hides
    /// the other key's problem.
    /// </summary>
    [Fact]
    public void Validate_ProblemsInTwoKeys_AreEachReportedUnderTheirOwn()
    {
        Problems(
            (MetadataKeys.Computed.Provider, "score:Int:risk:depends=nope"),
            (MetadataKeys.FileStorage.Folder, "docs:JSON:local:folder=a,depends=gone"),
            (MetadataKeys.Computed.Expression, "x:Float:Total * 2")).Should().BeEquivalentTo(
            "  dbo.Orders [computed-expr]: 'x:Float:Total * 2' - Computed expression contains an unsupported character '*'.",
            "  dbo.Orders [computed-plugin]: 'nope' - computed column 'score' references a column that does not exist",
            "  dbo.Orders [file-folder]: 'gone' - computed column 'docs' references a column that does not exist");
    }

    [Fact]
    public void Validate_ComputedSqlWithoutRawSql_FailsLoad()
    {
        Problems((MetadataKeys.Computed.Sql, "twice:Float:{Total} + {Total}")).Should().ContainSingle()
            .Which.Should().StartWith("  dbo.Orders [computed-sql]: 'twice:Float:{Total} + {Total}' - " +
                "Table 'Orders' declares a raw-SQL computed column 'twice'")
            .And.Contain("enable 'raw-sql' at the model level");
    }

    [Fact]
    public void Validate_ComputedSqlWithRawSql_Loads()
        => ProblemsWithRawSql((MetadataKeys.Computed.Sql, "twice:Float:{Total} + {Total}")).Should().BeEmpty();

    /// <summary>The control-token refusal used to wait for the first query that selects the field.</summary>
    [Fact]
    public void Validate_ComputedSqlWithControlTokens_FailsLoad()
    {
        ProblemsWithRawSql((MetadataKeys.Computed.Sql, "bad:Float:{Total} -- comment")).Should().Equal(
            "  dbo.Orders [computed-sql]: '{Total} -- comment' - Computed SQL column 'bad' contains unsupported SQL control tokens.");
    }

    [Fact]
    public void Validate_ExpressionWithAnUnknownFunction_FailsLoad()
    {
        Problems((MetadataKeys.Computed.Expression, "x:String:REVERSE(Name)")).Should().Equal(
            "  dbo.Orders [computed-expr]: 'x:String:REVERSE(Name)' - Unknown SQL function 'REVERSE'. " +
            "Allowed functions: UPPER, LOWER, LEN, BYTE_LEN, ABS, ROUND, COALESCE.");
    }

    [Fact]
    public void Validate_ExpressionWithAKnownFunctionInAnyCase_Loads()
        => Problems((MetadataKeys.Computed.Expression, "x:String:upper(coalesce(Name, 'none'))")).Should().BeEmpty();

    [Theory]
    [InlineData("c:String:Name || '; ' || Total")]
    [InlineData("c:String:Name || 'it''s; here' || Total")]
    [InlineData("c:String:';' || Name || ';' || Total")]
    public void Validate_SemicolonInAnExpressionLiteral_StaysInTheLiteral(string entry)
    {
        Problems((MetadataKeys.Computed.Expression, entry + "; t:String:Total;")).Should().BeEmpty();

        var columns = Columns(MetadataKeys.Computed.Expression, entry + "; t:String:Total;");

        columns.Select(c => c.Name).Should().Equal("c", "t");
        columns[0].ExpressionOrProvider.Should().Be(entry["c:String:".Length..]);
        columns[0].Dependencies.Should().Equal("Name", "Total");
    }

    [Theory]
    [InlineData("{Name} || '; ' || {Total}")]
    [InlineData("{Name} || 'it''s; here' || {Total}")]
    public void Validate_SemicolonInARawSqlLiteral_StaysInTheLiteral(string sql)
    {
        ProblemsWithRawSql((MetadataKeys.Computed.Sql, "c:String:" + sql)).Should().BeEmpty();

        Columns(MetadataKeys.Computed.Sql, "c:String:" + sql).Should().ContainSingle()
            .Which.ExpressionOrProvider.Should().Be(sql);
    }

    /// <summary>A separator outside every literal is still a statement separator.</summary>
    [Fact]
    public void RawSqlColumn_WithASemicolonOutsideALiteral_IsStillRefused()
    {
#pragma warning disable CS0618
        var column = new ComputedColumnDefinition("c", "String", ComputedColumnKind.Sql, "'a;'; DROP TABLE x", Array.Empty<string>());
        var table = DbModelTestFixture.Create()
            .WithTable("Orders", t => t.WithPrimaryKey("Id"))
            .Build().GetTableFromDbName("Orders");

        var act = () => column.RenderSqlExpression(table, BifrostQL.SqlServer.SqlServerDialect.Instance);
#pragma warning restore CS0618

        act.Should().Throw<BifrostQL.Core.Resolvers.BifrostExecutionError>().WithMessage("*control tokens*");
    }

    [Theory]
    [InlineData(MetadataKeys.Computed.Expression, "c:String:Name || '; ")]
    [InlineData(MetadataKeys.Computed.Expression, "c:String:Name || 'open")]
    [InlineData(MetadataKeys.Computed.Expression, "c:String:Name || 'it''")]
    [InlineData(MetadataKeys.Computed.Sql, "c:String:{Name} || '; ")]
    [InlineData(MetadataKeys.Computed.Sql, "c:String:{Name} || 'open")]
    public void Validate_UnclosedLiteral_FailsLoad(string key, string value)
    {
        ProblemsWithRawSql((key, value)).Should().Equal(
            $"  dbo.Orders [{key}]: '{value}' - Computed column entry '{value.Trim()}' has an unclosed '...' text literal; " +
            "close it with a single quote, and write a quote inside the text as ''.");
    }

    [Theory]
    [InlineData(MetadataKeys.Computed.Expression, "x:String", "name:Type:expression")]
    [InlineData(MetadataKeys.Computed.Expression, "x::Name", "name:Type:expression")]
    [InlineData(MetadataKeys.Computed.Expression, "x:String:", "name:Type:expression")]
    [InlineData(MetadataKeys.Computed.Expression, "1x:String:Name", "name:Type:expression")]
    [InlineData(MetadataKeys.Computed.Sql, "x:Float", "name:Type:expression")]
    [InlineData(MetadataKeys.Computed.Sql, "x y:Float:{Total}", "name:Type:expression")]
    [InlineData(MetadataKeys.Computed.Provider, "x:Int", "name:Type:provider[:depends=column,column]")]
    [InlineData(MetadataKeys.Computed.Provider, "x-y:Int:risk", "name:Type:provider[:depends=column,column]")]
    [InlineData(MetadataKeys.Computed.Provider, "x:Int:risk:depend=Total", "name:Type:provider[:depends=column,column]")]
    [InlineData(MetadataKeys.FileStorage.Folder, "docs:local", "name:provider:options or name:Type:provider:options")]
    [InlineData(MetadataKeys.FileStorage.Folder, "my docs:JSON:local:folder=a", "name:provider:options or name:Type:provider:options")]
    public void Validate_MalformedEntry_FailsLoadNamingItAndTheShape(string key, string entry, string shape)
    {
        // Behind a good entry: the good one must not make the broken one pass unnoticed.
        var good = key switch
        {
            MetadataKeys.Computed.Provider => "ok:Int:risk",
            MetadataKeys.FileStorage.Folder => "ok:JSON:local:folder=a",
            MetadataKeys.Computed.Sql => "ok:Float:{Total}",
            _ => "ok:String:Name",
        };
        var value = good + "; " + entry;

        ProblemsWithRawSql((key, value)).Should().Equal(
            $"  dbo.Orders [{key}]: '{value}' - Computed column entry '{entry}' is not '{shape}'; " +
            "the name must be a GraphQL name and the other parts must not be empty.");
    }

    [Theory]
    [InlineData("x:Float:ROUND()", "ROUND", "1 to 2", 0)]
    [InlineData("x:Float:round(Total, 2, 3)", "ROUND", "1 to 2", 3)]
    [InlineData("x:String:UPPER(Name, Name)", "UPPER", "exactly 1", 2)]
    [InlineData("x:Int:LEN()", "LEN", "exactly 1", 0)]
    [InlineData("x:String:COALESCE(Name)", "COALESCE", "at least 2", 1)]
    [InlineData("x:String:UPPER(COALESCE(Name))", "COALESCE", "at least 2", 1)]
    public void Validate_FunctionWithTheWrongArgumentCount_FailsLoad(string entry, string function, string expected, int count)
    {
        var value = "ok:String:Name; " + entry;

        Problems((MetadataKeys.Computed.Expression, value)).Should().Equal(
            $"  dbo.Orders [computed-expr]: '{value}' - Computed column entry '{entry}': " +
            $"SQL function '{function}' expects {expected} argument(s) but was called with {count}.");
    }

    [Theory]
    [InlineData("x:String:COALESCE(Name, Name, 'none')")]
    [InlineData("x:String:COALESCE(Name, 'none')")]
    [InlineData("x:Float:ROUND(Total, 2)")]
    [InlineData("x:Float:ROUND(Total)")]
    public void Validate_FunctionWithAnAllowedArgumentCount_Loads(string entry)
        => Problems((MetadataKeys.Computed.Expression, entry)).Should().BeEmpty();

    [Theory]
    [InlineData(MetadataKeys.Computed.Expression, "a:String:Name; ")]
    [InlineData(MetadataKeys.Computed.Expression, "; a:String:Name;;")]
    [InlineData(MetadataKeys.Computed.Sql, "a:Float:{Total};")]
    [InlineData(MetadataKeys.Computed.Provider, "a:Int:risk;")]
    [InlineData(MetadataKeys.Computed.Provider, "a:Int:owner's-risk; b:Int:risk:depends=Total")]
    [InlineData(MetadataKeys.FileStorage.Folder, "a:local:folder=x;")]
    public void Validate_EmptyEntries_Load(string key, string value)
        => ProblemsWithRawSql((key, value)).Should().BeEmpty();

    private static IReadOnlyList<ComputedColumnDefinition> Columns(string key, string value)
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.RawSql.Enabled, "enabled")
            .WithTable("Orders", t => t.WithSchema("dbo").WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar").WithColumn("Total", "decimal").WithMetadata(key, value))
            .Build();
        return ComputedColumnConfigCollector.FromTable(model.GetTableFromDbName("Orders"), model);
    }

    private static string[] Problems(params (string Key, string Value)[] metadata) => Problems(rawSql: false, metadata);

    private static string[] ProblemsWithRawSql(params (string Key, string Value)[] metadata) => Problems(rawSql: true, metadata);

    private static string[] Problems(bool rawSql, (string Key, string Value)[] metadata)
    {
        var fixture = DbModelTestFixture.Create();
        if (rawSql)
            fixture = fixture.WithModelMetadata(MetadataKeys.RawSql.Enabled, "enabled");
        var model = fixture
            .WithTable("Orders", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("Name", "nvarchar").WithColumn("Total", "decimal");
                foreach (var (key, value) in metadata)
                    t.WithMetadata(key, value);
            })
            .Build();
        try
        {
            ModelConfigValidator.Validate(model);
            return Array.Empty<string>();
        }
        catch (ModelConfigValidationException ex)
        {
            return ex.Message.Split(Environment.NewLine).Skip(1).ToArray();
        }
    }
}
