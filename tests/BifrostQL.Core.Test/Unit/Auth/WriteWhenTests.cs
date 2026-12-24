using BifrostQL.Core.Auth;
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

namespace BifrostQL.Core.Test.Unit.Auth;

/// <summary>
/// <c>policy-write-when</c>: the condition grammar, what model load refuses, and the SQL it
/// compiles to on every dialect. The writes themselves are in <c>WriteWhenIntegrationTests</c>.
/// </summary>
public sealed class WriteWhenTests
{
    public static IEnumerable<object[]> AllDialects => new[]
    {
        new object[] { SqlServerDialect.Instance, SqlFlavor.SqlServer },
        new object[] { PostgresDialect.Instance, SqlFlavor.Postgres },
        new object[] { MySqlDialect.Instance, SqlFlavor.MySql },
        new object[] { SqliteDialect.Instance, SqlFlavor.Sqlite },
    };

    private static IDbModel Model(string? when, string? code = "closed", string? actions = null)
        => DbModelTestFixture.Create()
            .WithTable("items", t =>
            {
                t.WithSchema("public").WithPrimaryKey("id")
                    .WithColumn("is_protected", "bit")
                    .WithColumn("quantity", "int")
                    .WithColumn("status", "varchar")
                    .WithColumn("locked_at", "datetime2", isNullable: true);
                if (when is not null)
                    t.WithMetadata(MetadataKeys.Policy.WriteWhen, when);
                if (code is not null)
                    t.WithMetadata(MetadataKeys.Policy.WriteWhenCode, code);
                if (actions is not null)
                    t.WithMetadata(MetadataKeys.Policy.WriteWhenActions, actions);
            })
            .Build();

    private static WriteWhenRule Rule(string when, string? actions = null)
    {
        var model = Model(when, actions: actions);
        return WriteWhen.For(model, model.GetTableFromDbName("items"))!;
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void ACondition_CompilesToAndedTerms_WithEveryValueBound(ISqlDialect dialect, SqlFlavor flavor)
    {
        var rule = Rule("is_protected = false AND quantity<>-3 and status = 'it''s and ''done''' and locked_at IS NULL and id is not null");
        var parameters = new SqlParameterCollection();

        var sql = rule.Render(dialect, parameters);

        string Q(string id) => dialect.EscapeIdentifier(id);
        sql.Should().Be(
            $"{Q("is_protected")} = @p0 AND {Q("quantity")} <> @p1 AND {Q("status")} = @p2 AND " +
            $"{Q("locked_at")} IS NULL AND {Q("id")} IS NOT NULL");
        parameters.Parameters.Select(p => p.Value).Should().Equal(false, -3, "it's and 'done'");
        SqlSyntax.AssertValid($"SELECT CASE WHEN ({sql}) THEN 1 ELSE 0 END FROM {dialect.TableReference("s", "items")};", flavor);
    }

    [Fact]
    public void ATimestampTerm_ReadsTheSqliteColumnInTheFormOfItsValue()
    {
        var model = DbModelTestFixture.Create().WithTable("items", t => t.WithSchema("main").WithPrimaryKey("id")
            .WithColumn("closed_at", "datetime", isNullable: true)
            .WithMetadata(MetadataKeys.Policy.WriteWhen, "closed_at = '2026-01-02T03:04:05'")
            .WithMetadata(MetadataKeys.Policy.WriteWhenCode, "closed")).Build();
        var rule = WriteWhen.For(model, model.GetTableFromDbName("items"))!;
        var dialect = SqliteDialect.Instance;

        var sql = rule.Render(dialect, new SqlParameterCollection());

        var column = dialect.EscapeIdentifier("closed_at");
        sql.Should().Be($"{dialect.ComparisonColumnReference(column, "datetime", "x")} = {dialect.CastParameterReference("@p0", "datetime")}")
            .And.NotStartWith($"{column} =", "the stored text is normalised like the parameter");
    }

    [Fact]
    public void ModelLoad_RefusesTheRuleOnATableWithNoPrimaryKey()
    {
        var model = DbModelTestFixture.Create().WithTable("items", t => t.WithSchema("public").WithColumn("status", "varchar")
            .WithMetadata(MetadataKeys.Policy.WriteWhen, "status = 'open'")
            .WithMetadata(MetadataKeys.Policy.WriteWhenCode, "closed")).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<ModelConfigValidationException>().WithMessage("*the table has no primary key*");
    }

    /// <summary>A new error code must join the reserved ones, or an app could declare it.</summary>
    [Fact]
    public void EveryErrorCodeConstant_IsReserved()
    {
        var owners = new[] { typeof(WriteWhen).Assembly, typeof(BifrostExecutionError).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsGenericTypeDefinition && DeclaredRefusalCode.CodesOf(t).Any());

        owners.Should().BeSubsetOf(DeclaredRefusalCode.CodeOwners);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("update", true, false)]
    [InlineData("Delete", false, true)]
    [InlineData("update, delete", true, true)]
    public void Actions_DefaultToBoth(string? actions, bool update, bool delete)
    {
        var rule = Rule("quantity = 1", actions);

        rule.Judges(MutationType.Update).Should().Be(update);
        rule.Judges(MutationType.Delete).Should().Be(delete);
        rule.Judges(MutationType.Insert).Should().BeFalse();
    }

    [Theory]
    [InlineData("nope = 1", "column 'nope' does not exist")]
    [InlineData("quantity = 'many'", "cannot be read as 'quantity'")]
    [InlineData("quantity = 99999999999", "cannot be read as 'quantity'")]
    [InlineData("locked_at = 'garbage'", "cannot be read as 'locked_at'")]
    [InlineData("locked_at <> '2026-13-01'", "cannot be read as 'locked_at'")]
    [InlineData("status = 5", "put the value in single quotes")]
    [InlineData("status = done", "must be 'column = literal'")]
    [InlineData("quantity > 1", "must be 'column = literal'")]
    [InlineData("quantity = 1 or quantity = 2", "must be 'column = literal'")]
    [InlineData("quantity = 1 and", "must be 'column = literal'")]
    [InlineData("quantity = 1, quantity = 2", "must be 'column = literal'")]
    [InlineData("status = 'x'; DROP TABLE items", "must be 'column = literal'")]
    [InlineData("status = 'open", "must be 'column = literal'")]
    [InlineData("quantity = quantity", "must be 'column = literal'")]
    [InlineData(" ", "the condition is empty")]
    public void ModelLoad_RefusesAConditionItCannotRead(string when, string reason)
    {
        var act = () => ModelConfigValidator.Validate(Model(when));
        act.Should().Throw<ModelConfigValidationException>()
            .WithMessage($"*public.items [{MetadataKeys.Policy.WriteWhen}]*{reason}*");
    }

    [Theory]
    [InlineData(null, null, "must be an error code")]
    [InlineData("has space", null, "must be an error code")]
    [InlineData("1st", null, "must be an error code")]
    [InlineData("access_denied", null, "one of BifrostQL's own error codes")]
    [InlineData("pending_approval", null, "one of BifrostQL's own error codes")]
    [InlineData("TOKEN_READ_ONLY", null, "one of BifrostQL's own error codes")]
    [InlineData("DATABASE_ERROR", null, "one of BifrostQL's own error codes")]
    [InlineData("CONFLICT", null, "one of BifrostQL's own error codes")]
    [InlineData("closed", "insert", "action 'insert' must be 'update' or 'delete'")]
    [InlineData("closed", ",", "must list update, delete or both")]
    public void ModelLoad_RefusesABadCodeOrActionList(string? code, string? actions, string reason)
    {
        var act = () => ModelConfigValidator.Validate(Model("quantity = 1", code, actions));
        act.Should().Throw<ModelConfigValidationException>().WithMessage($"*{reason}*");
    }

    [Theory]
    [InlineData("closed", null)]
    [InlineData(null, "update")]
    public void ModelLoad_RefusesACodeOrActionsWithoutACondition(string? code, string? actions)
    {
        var act = () => ModelConfigValidator.Validate(Model(null, code, actions));
        act.Should().Throw<ModelConfigValidationException>()
            .WithMessage($"*the table has no '{MetadataKeys.Policy.WriteWhen}'*");
    }

    [Fact]
    public void ModelLoad_AcceptsTheRule()
    {
        var act = () => ModelConfigValidator.Validate(Model("is_protected = false and locked_at is null", "item_closed", "update"));
        act.Should().NotThrow();
    }
}
