using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// <c>constraint-messages</c>: the one parse (<see cref="ConstraintMessages.FromTable"/>) that model
/// load validates with and <see cref="DatabaseErrorMapping.Apply"/> answers with. A listed
/// constraint answers with the operator's sentence, its code and constraint, and the columns'
/// GraphQL field names; an unlisted one, an unclassified error and a host mapper's answer are
/// left alone.
/// </summary>
public sealed class ConstraintMessagesTests
{
    private const string Sentence = "Another client already uses this email, so pick one.";

    private sealed class FakeDbException(string message, string? sqlState) : DbException(message)
    {
        public override string? SqlState => sqlState;
    }

    private static IDbModel Model(string? clients, string? projects = null) => DbModelTestFixture.Create()
        .WithTable("clients", t =>
        {
            t.WithSchema("public").WithPrimaryKey("id")
                .WithColumn("e-mail", "nvarchar", graphQlName: "e_mail")
                .WithColumn("name", "nvarchar");
            if (clients is not null)
                t.WithMetadata(MetadataKeys.Validation.ConstraintMessages, clients);
        })
        .WithTable("projects", t =>
        {
            t.WithSchema("public").WithPrimaryKey("id").WithColumn("budget", "int");
            if (projects is not null)
                t.WithMetadata(MetadataKeys.Validation.ConstraintMessages, projects);
        })
        .Build();

    /// <summary>A unique violation on <paramref name="constraint"/>, as BifrostQL classifies it.</summary>
    private static BifrostExecutionError Unique(string constraint)
    {
        var driver = new FakeDbException("23505: duplicate key value violates unique constraint", "23505");
        driver.Data["ConstraintName"] = constraint;
        return BifrostExecutionError.FromDatabaseException(driver);
    }

    [Fact]
    public void ListedConstraint_AnswersTheSentence_WithItsCode_Constraint_AndGraphQlFieldNames()
    {
        var raised = Unique("clients_email_unique");

        var answer = DatabaseErrorMapping.Apply(raised, services: null,
            Model($"clients_email_unique[e-mail, name] = {Sentence} | other_fk = Unused."));

        answer.Message.Should().Be(Sentence);
        answer.ErrorCode.Should().Be(BifrostExecutionError.ConflictCode);
        answer.ConstraintName.Should().Be("clients_email_unique");
        answer.Columns.Should().Equal("e_mail", "name");
        answer.Columns.Should().NotContain("e-mail");
        answer.InnerException.Should().BeSameAs(raised);
    }

    [Fact]
    public void ListedConstraint_OnAnotherTable_IsFound()
    {
        var answer = DatabaseErrorMapping.Apply(Unique("projects_budget_positive"), services: null,
            Model(clients: null, projects: "projects_budget_positive[budget] = The budget must be positive."));

        answer.Message.Should().Be("The budget must be positive.");
        answer.Columns.Should().Equal("budget");
    }

    [Fact]
    public void ListedConstraint_WithoutColumns_HasNoColumns()
    {
        var answer = DatabaseErrorMapping.Apply(Unique("clients_email_unique"), services: null,
            Model($"clients_email_unique = {Sentence}"));

        answer.Message.Should().Be(Sentence);
        answer.Columns.Should().BeNull();
    }

    [Fact]
    public void UnlistedConstraint_KeepsTheGenericAnswer()
    {
        var raised = Unique("clients_code_unique");

        var answer = DatabaseErrorMapping.Apply(raised, services: null, Model($"clients_email_unique = {Sentence}"));

        answer.Should().BeSameAs(raised);
        answer.Message.Should().Be(BifrostExecutionError.ConflictMessage);
    }

    [Fact]
    public void AnErrorBifrostDidNotClassify_IsNotReworded_EvenWithAConstraintName()
    {
        var hookError = new BifrostExecutionError("A hook's own refusal.")
        {
            ErrorCode = BifrostExecutionError.ConflictCode,
            ConstraintName = "clients_email_unique",
        };

        var answer = DatabaseErrorMapping.Apply(hookError, services: null, Model($"clients_email_unique = {Sentence}"));

        answer.Should().BeSameAs(hookError);
    }

    [Fact]
    public void HostMapper_Wins()
    {
        var mapped = new BifrostExecutionError("host") { ErrorCode = "HOST" };
        var services = new ServiceCollection()
            .AddSingleton<IDatabaseErrorMapper>(new FixedMapper(mapped))
            .BuildServiceProvider();

        var answer = DatabaseErrorMapping.Apply(Unique("clients_email_unique"), services, Model($"clients_email_unique = {Sentence}"));

        answer.Should().BeSameAs(mapped);
    }

    [Theory]
    [InlineData("clients_email_unique[phone] = Taken.", "column 'phone'")]
    [InlineData("clients_email_unique Taken.", "has no '='")]
    [InlineData("clients_email_unique[e-mail] =", "no sentence")]
    [InlineData("= Taken.", "names no constraint")]
    [InlineData("clients_email_unique[] = Taken.", "empty column bracket")]
    [InlineData("clients_email_unique[e-mail = Taken.", "malformed column bracket")]
    [InlineData("a = One. | a = Two.", "listed twice")]
    [InlineData("a = One. || b = Two.", "an entry is empty")]
    public void ModelLoad_RefusesAMalformedList(string value, string reason)
    {
        var act = () => ModelConfigValidator.Validate(Model(value));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.Validation.ConstraintMessages).And.Contain(reason);
    }

    [Fact]
    public void ModelLoad_RefusesAConstraintListedOnTwoTables()
    {
        var act = () => ModelConfigValidator.Validate(Model("shared = One.", "shared = Two."));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("constraint 'shared' is also listed on public.clients");
    }

    [Fact]
    public void ModelLoad_AcceptsAWellFormedList()
    {
        var act = () => ModelConfigValidator.Validate(
            Model($"clients_email_unique[e-mail] = {Sentence} | projects_client_fk = Still has projects.", "budget_ck[budget] = Positive."));

        act.Should().NotThrow();
    }

    // ---- The sentence answers only for the table the refusal is about ----

    /// <summary>A PostgreSQL check refusal, which names the table it belongs to.</summary>
    private static BifrostExecutionError PostgresCheck(string constraint, string table)
    {
        var driver = new FakeDbException("23514: new row violates check constraint", "23514");
        driver.Data["ConstraintName"] = constraint;
        driver.Data["SchemaName"] = "public";
        driver.Data["TableName"] = table;
        return BifrostExecutionError.FromDatabaseException(driver);
    }

    [Fact]
    public void ReportedTable_OtherThanTheLister_KeepsTheGenericAnswer()
    {
        var model = Model(clients: null, projects: "amount_positive[budget] = The budget must be positive.");

        DatabaseErrorMapping.Apply(PostgresCheck("amount_positive", "projects"), services: null, model)
            .Message.Should().Be("The budget must be positive.");
        var other = DatabaseErrorMapping.Apply(PostgresCheck("amount_positive", "clients"), services: null, model);
        other.Message.Should().Be(BifrostExecutionError.CheckViolationMessage);
        other.Columns.Should().BeNull();
    }

    private const string OwnerSentence = "This owner does not exist.";

    /// <summary>
    /// owners_a/pets_a joined by <c>owner_fk</c>, listed on the parent; with
    /// <paramref name="twice"/>, owners_b/pets_b joined by another key of the same name.
    /// </summary>
    private static IDbModel OwnersModel(bool twice)
    {
        var fixture = DbModelTestFixture.Create();
        foreach (var suffix in new[] { "a", "b" })
        {
            fixture
                .WithTable($"owners_{suffix}", t =>
                {
                    t.WithSchema("shop").WithPrimaryKey("id");
                    if (suffix == "a")
                        t.WithMetadata(MetadataKeys.Validation.ConstraintMessages, $"owner_fk = {OwnerSentence}");
                })
                .WithTable($"pets_{suffix}", t => t.WithSchema("shop").WithPrimaryKey("id").WithColumn("owner_id", "int"));
        }
        fixture.WithForeignKey("owner_fk", "pets_a", "owner_id", "owners_a", "id", schema: "shop");
        if (twice)
            fixture.WithForeignKey("owner_fk", "pets_b", "owner_id", "owners_b", "id", schema: "shop");
        return fixture.Build();
    }

    /// <summary>A MySQL foreign-key refusal (1452), which names the constraint but no table.</summary>
    private static BifrostExecutionError MySqlForeignKey()
    {
        var driver = new FakeDbException(
            "Cannot add or update a child row: a foreign key constraint fails (`shop`.`pets_b`, CONSTRAINT `owner_fk` FOREIGN KEY (`owner_id`) REFERENCES `owners_b` (`id`))",
            "23000");
        driver.Data["Server Error Code"] = 1452;
        return BifrostExecutionError.FromDatabaseException(driver);
    }

    [Fact]
    public void NoReportedTable_ForeignKeyNameOnOneKey_AnswersTheSentence()
    {
        DatabaseErrorMapping.Apply(MySqlForeignKey(), services: null, OwnersModel(twice: false))
            .Message.Should().Be(OwnerSentence);
    }

    [Fact]
    public void NoReportedTable_ForeignKeyNameOnTwoKeys_IsAmbiguous_AndKeepsTheGenericAnswer()
    {
        DatabaseErrorMapping.Apply(MySqlForeignKey(), services: null, OwnersModel(twice: true))
            .Message.Should().Be(BifrostExecutionError.ForeignKeyViolationMessage);
    }

    private sealed class FixedMapper(BifrostExecutionError answer) : IDatabaseErrorMapper
    {
        public BifrostExecutionError? Map(DatabaseConstraintViolation violation) => answer;
    }
}
