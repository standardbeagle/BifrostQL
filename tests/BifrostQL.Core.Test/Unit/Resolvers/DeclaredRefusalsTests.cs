using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// The parsers of <c>db-refusal</c> and <c>db-refusal-constraint</c>
/// (<see cref="DeclaredRefusals"/>), and that model load refuses what they cannot read. What a
/// client sees is proven on real engines in <c>DeclaredRefusalIntegrationTests</c>.
/// </summary>
public sealed class DeclaredRefusalsTests
{
    private static IDbModel Model(string? refusal = null, string? constraint = null)
    {
        var fixture = DbModelTestFixture.Create();
        if (refusal is not null)
            fixture = fixture.WithModelMetadata(MetadataKeys.Model.DbRefusal, refusal);
        return fixture
            .WithTable("bookings", t =>
            {
                t.WithSchema("public").WithPrimaryKey("id").WithColumn("slot", "int", isNullable: false);
                if (constraint is not null)
                    t.WithMetadata(MetadataKeys.Validation.DbRefusalConstraint, constraint);
            })
            .Build();
    }

    [Fact]
    public void ByPrefix_ReadsTheCodeFromThePrefixOrTheArrow_LongestPrefixFirst()
    {
        var rules = DeclaredRefusals.ByPrefix(Model("23514 prefix booking_refused: | P0001 prefix This week is locked: -> week_locked"));

        rules.Should().Equal(
            new DeclaredRefusals.PrefixRule("P0001", "This week is locked:", "week_locked"),
            new DeclaredRefusals.PrefixRule("23514", "booking_refused:", "booking_refused"));
        DeclaredRefusals.ByPrefix(Model()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("23514", "is not '<database error code> prefix")]
    [InlineData("23514 starts booking_refused:", "is not '<database error code> prefix")]
    [InlineData("23514 prefix", "is not '<database error code> prefix")]
    [InlineData("23514 prefix a: |", "is not '<database error code> prefix")]
    [InlineData("23-514 prefix booking_refused:", "is not a database error code")]
    [InlineData("23514 prefix -> booking_refused", "has no prefix")]
    [InlineData("23514 prefix Booking refused:", "must be an error code")]
    [InlineData("23514 prefix x: -> CONFLICT", "BifrostQL's own")]
    [InlineData("40P01 prefix deadlock", "deadlock")]
    [InlineData("1205 prefix Transaction", "deadlock")]
    [InlineData("1213 prefix Deadlock -> retry_me", "deadlock")]
    [InlineData("23514 prefix a: | 23514 prefix a: -> b", "listed twice")]
    public void ABadRefusal_IsRefusedAtModelLoad(string refusal, string reason)
    {
        var act = () => ModelConfigValidator.Validate(Model(refusal));

        act.Should().Throw<Exception>().WithMessage($"*{MetadataKeys.Model.DbRefusal}*{reason}*");
    }

    [Theory]
    [InlineData("bookings_slot_unique", "is not 'constraint_name -> code'")]
    [InlineData("-> slot_taken", "is not 'constraint_name -> code'")]
    [InlineData("a -> b -> c", "is not 'constraint_name -> code'")]
    [InlineData("a -> ACCESS_DENIED", "BifrostQL's own")]
    [InlineData("a -> b | A -> c", "listed twice")]
    public void ABadConstraintCode_IsRefusedAtModelLoad(string constraint, string reason)
    {
        var act = () => ModelConfigValidator.Validate(Model(constraint: constraint));

        act.Should().Throw<Exception>().WithMessage($"*{MetadataKeys.Validation.DbRefusalConstraint}*{reason}*");
    }

    [Fact]
    public void WellFormedKeys_AreAcceptedAtModelLoad()
    {
        var act = () => ModelConfigValidator.Validate(
            Model("23514 prefix booking_refused: | 50000 prefix Locked: -> week_locked", "bookings_slot_unique -> slot_taken"));

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(false, "slot_taken")]
    [InlineData(true, null)]
    public void AConstraintCode_AnswersOnlyForTheTableTheViolationNames(bool nameRecurs, string? whenNoTableIsNamed)
    {
        // The other table has a unique index of the same name and declares nothing for it.
        var model = DbModelTestFixture.Create()
            .WithTable("bookings", t => t.WithSchema("public").WithPrimaryKey("id").WithColumn("slot", "int")
                .WithIndex("bookings_slot_unique", isUnique: true, columns: "slot")
                .WithMetadata(MetadataKeys.Validation.DbRefusalConstraint, "bookings_slot_unique -> slot_taken"))
            .WithTable("visits", t => t.WithSchema("public").WithPrimaryKey("id").WithColumn("slot", "int")
                .WithIndex("bookings_slot_unique", isUnique: nameRecurs, columns: "slot"))
            .Build();
        string? CodeOn(string? table, string? schema = null) => DeclaredRefusals.CodeFor(
            model, new DatabaseConstraintViolation(DatabaseConstraintKind.Unique, "bookings_slot_unique", schema, table), "bookings_slot_unique");

        CodeOn("bookings", "public").Should().Be("slot_taken");
        CodeOn("visits", "public").Should().BeNull();
        CodeOn(null).Should().Be(whenNoTableIsNamed, "MySQL before 8.0.19 names no table");
        CodeOn("bookings", "archive").Should().BeNull("another schema's constraint of the same name is not this one");
    }
}
