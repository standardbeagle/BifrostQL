using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

/// <summary>
/// <c>auto-filter</c> alternatives (<c>a:x,b:y | c:z</c> is <c>(a AND b) OR c</c>): the one
/// parser, the config validator that calls it, the read filter, and the OR rendered on the
/// keyed-write path. End-to-end reads and writes: <c>AutoFilterAlternativesTests</c> in
/// BifrostQL.Server.Test.
/// </summary>
public class AutoFilterAlternativesTests
{
    private const string Value = "person_id:visible_person_ids, org_id:org_id | project_id:managed_project_ids";

    private static IDbModel Model(string value) => DbModelTestFixture.Create()
        .WithTable("TimeEntries", t => t
            .WithSchema("dbo")
            .WithPrimaryKey("Id")
            .WithColumn("person_id", "int")
            .WithColumn("org_id", "int")
            .WithColumn("project_id", "int")
            .WithMetadata(MetadataKeys.Security.AutoFilter, value))
        .Build();

    private static Dictionary<string, object?> Caller() => new()
    {
        ["visible_person_ids"] = new object[] { 1L, 2L },
        ["org_id"] = 7L,
        ["managed_project_ids"] = new object[] { 20L },
    };

    [Fact]
    public void Parse_SplitsAlternativesThenMappings()
    {
        var alternatives = AutoFilterTransformer.ParseAlternatives(Value, "dbo.TimeEntries");

        alternatives.Select(a => a.Select(m => $"{m.Column}:{m.Claim}"))
            .Should().BeEquivalentTo(new[]
            {
                new[] { "person_id:visible_person_ids", "org_id:org_id" },
                new[] { "project_id:managed_project_ids" },
            }, o => o.WithStrictOrdering());
    }

    [Theory]
    [InlineData("person_id:p |")]
    [InlineData("| person_id:p")]
    [InlineData("person_id:p || project_id:q")]
    public void Parse_EmptyAlternative_IsRefused_AndTheValidatorSaysTheSame(string value)
    {
        var parse = () => AutoFilterTransformer.ParseAlternatives(value, "dbo.TimeEntries");
        var message = parse.Should().Throw<BifrostExecutionError>().Which.Message;
        message.Should().Contain("alternative");

        var validate = () => ModelConfigValidator.Validate(Model(value));
        validate.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(message);
    }

    [Fact]
    public void Validate_UnknownColumnInALaterAlternative_IsReported()
    {
        var validate = () => ModelConfigValidator.Validate(Model("person_id:p | missing_col:q"));

        validate.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("missing_col").And.Contain(MetadataKeys.Security.AutoFilter);
        ModelConfigValidator.Validate(Model(Value));
    }

    [Fact]
    public void ReadFilter_IsAnOrOfTheAlternatives_EachAnAnd()
    {
        var model = Model(Value);
        var filter = AutoFilterTransformer.CallerFilter(model, model.GetTableFromDbName("TimeEntries"), Caller())!;

        filter.FilterType.Should().Be(FilterType.Or);
        filter.Or.Should().HaveCount(2);
        filter.Or[0].FilterType.Should().Be(FilterType.And);
        filter.Or[0].And.Select(f => f.ColumnName).Should().Equal("person_id", "org_id");
        filter.Or[1].ColumnName.Should().Be("project_id");
    }

    [Fact]
    public void ReadFilter_MissingClaimInAnyAlternative_FailsClosed()
    {
        var model = Model(Value);
        var caller = Caller();
        caller.Remove("managed_project_ids");

        var act = () => AutoFilterTransformer.CallerFilter(model, model.GetTableFromDbName("TimeEntries"), caller);

        act.Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
    }

    [Fact]
    public void ReadFilter_RendersAsAParenthesizedOr()
    {
        var model = Model(Value);
        var filter = AutoFilterTransformer.CallerFilter(model, model.GetTableFromDbName("TimeEntries"), Caller())!;

        var parts = filter.RenderParts(model, SqlServerDialect.Instance, new SqlParameterCollection(), null);

        // The OR is outermost and the first alternative's AND sits whole inside it.
        var where = parts.Where!;
        where.Should().StartWith("((((").And.EndWith(")");
        var or = where.IndexOf(") OR (", StringComparison.Ordinal);
        or.Should().BeGreaterThan(0, where);
        where[..or].Should().Contain("([TimeEntries].[person_id] IN (@p0,@p1)) AND ([TimeEntries].[org_id] = @p2)");
        where[or..].Should().Contain("[TimeEntries].[project_id] IN (@p3)").And.NotContain(" AND ");
        AssertParses("SELECT 1 FROM [dbo].[TimeEntries] WHERE " + where, 4);
    }

    /// <summary>
    /// The keyed-write renderer refused every OR before; the alternatives reach it as the
    /// UPDATE/DELETE scope.
    /// </summary>
    [Fact]
    public void WriteScope_RendersTheOr_AndAnEmptyAlternativeAsOneEqualsZero()
    {
        var model = Model(Value);
        var caller = Caller();
        caller["managed_project_ids"] = Array.Empty<object>();
        var filter = AutoFilterTransformer.CallerFilter(model, model.GetTableFromDbName("TimeEntries"), caller)!;

        var (where, parameters) = MutationCommandExecutor.RenderAdditionalFilter(filter, SqlServerDialect.Instance);

        where.Should().Be(" AND (((([person_id] IN (@p0,@p1)) AND ([org_id] = @p2)) OR (1 = 0)))");
        parameters.Should().HaveCount(3);
        AssertParses("UPDATE [dbo].[TimeEntries] SET [org_id] = 1 WHERE [Id] = 1" + where, 3);
    }

    private static void AssertParses(string statement, int parameterCount)
    {
        var declare = "DECLARE " + string.Join(", ", Enumerable.Range(0, parameterCount).Select(i => $"@p{i} int")) + "; ";
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(declare + statement);
        parser.Parse(reader, out var errors);
        errors.Should().BeEmpty(statement);
    }
}
