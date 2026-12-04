using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// <c>:root { db-error-passthrough: … }</c>: the one parse (<see cref="DatabaseErrorMapping.PassthroughCodes"/>)
/// that model load validates with and the GraphQL dispatcher answers with
/// (<see cref="DatabaseErrorMapping.Apply"/>). A listed code answers <c>VALIDATION_FAILED</c> with the
/// database's message, logged through <see cref="BifrostErrorSink"/> at Debug; an unlisted one, or a
/// model with no list, keeps the sanitized answer; a host's mapper answers first.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class DatabaseErrorPassthroughTests
{
    private const string Refusal = "This week is locked. Ask an administrator to unlock it.";

    private sealed class FakeDbException(string message, string? sqlState) : DbException(message)
    {
        public override string? SqlState => sqlState;
    }

    private static IDbModel Model(string? passthrough)
    {
        var fixture = DbModelTestFixture.Create();
        if (passthrough is not null)
            fixture = fixture.WithModelMetadata(MetadataKeys.Model.DbErrorPassthrough, passthrough);
        return fixture
            .WithTable("weeks", t => t.WithSchema("public").WithPrimaryKey("id").WithColumn("locked", "bit", isNullable: false))
            .Build();
    }

    /// <summary>A trigger's <c>RAISE EXCEPTION … USING CONSTRAINT</c>, as BifrostQL first classifies it.</summary>
    private static BifrostExecutionError Raised(string sqlState = "P0001")
    {
        var driver = new FakeDbException($"{sqlState}: {Refusal}\n\nDETAIL: secret-detail", sqlState);
        driver.Data["MessageText"] = Refusal;
        driver.Data["ConstraintName"] = "week_lock";
        return BifrostExecutionError.FromDatabaseException(driver);
    }

    [Fact]
    public void ListedCode_AnswersValidationFailed_WithTheDatabaseMessage_AndConstraint_LoggedAtDebug()
    {
        using var sink = new ErrorSinkCapture();
        var raised = Raised();

        var answer = DatabaseErrorMapping.Apply(raised, services: null, Model("P0001, 45000"));

        answer.ErrorCode.Should().Be(BifrostExecutionError.ValidationFailedCode);
        answer.Message.Should().Be(Refusal);
        answer.ConstraintName.Should().Be("week_lock");
        answer.InnerException.Should().BeSameAs(raised, "the driver error stays on the chain for the server log");
        sink.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Debug);
        sink.Messages.Single().Should().Contain(MetadataKeys.Model.DbErrorPassthrough).And.NotContain(Refusal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("P0002, 23514")]
    public void UnlistedCode_KeepsTheSanitizedAnswer(string? passthrough)
    {
        var raised = Raised();

        var answer = DatabaseErrorMapping.Apply(raised, services: null, Model(passthrough));

        answer.Should().BeSameAs(raised);
        answer.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
        answer.Message.Should().NotContain("locked");
    }

    [Fact]
    public void NoModel_KeepsTheSanitizedAnswer()
    {
        var raised = Raised();

        DatabaseErrorMapping.Apply(raised, services: null).Should().BeSameAs(raised);
    }

    [Fact]
    public void AHostMapper_AnswersBeforeThePassthroughList()
    {
        var driver = new FakeDbException("23514: violates check constraint \"budget_positive\"", "23514");
        driver.Data["ConstraintName"] = "budget_positive";
        var check = BifrostExecutionError.FromDatabaseException(driver);
        var services = new ServiceCollection().AddSingleton<IDatabaseErrorMapper, BudgetMapper>().BuildServiceProvider();

        var mapped = DatabaseErrorMapping.Apply(check, services, Model("23514"));
        mapped.ErrorCode.Should().Be("budget_rule");

        // Control: without the mapper the listed 23514 passes the engine's text through.
        DatabaseErrorMapping.Apply(check, new ServiceCollection().BuildServiceProvider(), Model("23514"))
            .ErrorCode.Should().Be(BifrostExecutionError.ValidationFailedCode);
    }

    private sealed class BudgetMapper : IDatabaseErrorMapper
    {
        public BifrostExecutionError? Map(DatabaseConstraintViolation violation)
            => violation.Kind == DatabaseConstraintKind.Check ? new BifrostExecutionError("budget: must be positive.") { ErrorCode = "budget_rule" } : null;
    }

    [Fact]
    public void PassthroughCodes_ReadsACommaSeparatedList_CaseInsensitively()
    {
        var codes = DatabaseErrorMapping.PassthroughCodes(Model(" P0001 , 45000,50001 "));

        codes.Should().BeEquivalentTo("P0001", "45000", "50001");
        codes.Should().Contain("p0001");
        DatabaseErrorMapping.PassthroughCodes(Model(null)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("P0001, P*", "'P*' is not a database error code")]
    [InlineData("P0001;45000", "'P0001;45000' is not a database error code")]
    [InlineData("12345678901", "'12345678901' is not a database error code")]
    [InlineData(" , ", "names no database error code")]
    public void MalformedList_IsRefusedAtModelLoad(string passthrough, string reason)
    {
        var act = () => ModelConfigValidator.Validate(Model(passthrough));

        act.Should().Throw<Exception>().WithMessage($"*{MetadataKeys.Model.DbErrorPassthrough}*{reason}*");
    }

    [Fact]
    public void WellFormedList_IsAcceptedAtModelLoad()
    {
        var act = () => ModelConfigValidator.Validate(Model("P0001, 45000, 50000, 1811"));

        act.Should().NotThrow();
    }
}
