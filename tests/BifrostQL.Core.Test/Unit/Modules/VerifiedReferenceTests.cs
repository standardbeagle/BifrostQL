using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Modules;

/// <summary>
/// What a batch remembers of the parents it has checked: only an accepted row, only during the
/// phase that writes nothing, and never two keys as one.
/// </summary>
public sealed class VerifiedReferenceTests
{
    private static readonly IDbModel Model = DbModelTestFixture.Create()
        .WithTable("parents", t => t.WithSchema("dbo").WithPrimaryKey("id"))
        .WithTable("others", t => t.WithSchema("dbo").WithPrimaryKey("id"))
        .Build();

    private static readonly IDbTable Parents = Model.GetTableFromDbName("parents");

    private static MutationTransformContext Context() => new()
    {
        Model = Model,
        UserContext = new Dictionary<string, object?>(),
    };

    private static Dictionary<string, object?> Key(object? id) => new() { ["id"] = id };

    [Fact]
    public void A_context_outside_the_phase_remembers_nothing()
    {
        var context = Context();
        context.RememberReference(Parents, Key(1));
        context.ReferenceVerified(Parents, Key(1)).Should().BeFalse();
    }

    [Fact]
    public void A_remembered_row_is_known_to_every_context_of_the_phase()
    {
        var phase = Context().WithVerifiedReferences();
        phase.With().RememberReference(Parents, Key(1));

        phase.With().ReferenceVerified(Parents, Key(1)).Should().BeTrue();
        phase.ReferenceVerified(Parents, Key(2)).Should().BeFalse();
        phase.ReferenceVerified(Model.GetTableFromDbName("others"), Key(1)).Should().BeFalse();
        Context().WithVerifiedReferences().ReferenceVerified(Parents, Key(1)).Should().BeFalse();
    }

    public static TheoryData<object, object> DistinctKeys => new()
    {
        { "a", "A" },
        { 1, "1" },
        // Values whose text drops part of the value are never remembered.
        { new byte[] { 1 }, new byte[] { 2 } },
        { new DateTime(2026, 1, 1).AddTicks(1), new DateTime(2026, 1, 1).AddTicks(2) },
    };

    [Theory]
    [MemberData(nameof(DistinctKeys))]
    public void Two_keys_are_never_taken_for_one(object accepted, object other)
    {
        var phase = Context().WithVerifiedReferences();
        phase.RememberReference(Parents, Key(accepted));
        phase.ReferenceVerified(Parents, Key(other)).Should().BeFalse();
    }

    [Fact]
    public void Composite_keys_do_not_run_together()
    {
        var phase = Context().WithVerifiedReferences();
        phase.RememberReference(Parents, new Dictionary<string, object?> { ["a"] = "x1:A", ["b"] = "y" });
        phase.ReferenceVerified(Parents, new Dictionary<string, object?> { ["a"] = "x", ["b"] = "1:Ay" }).Should().BeFalse();
    }
}
