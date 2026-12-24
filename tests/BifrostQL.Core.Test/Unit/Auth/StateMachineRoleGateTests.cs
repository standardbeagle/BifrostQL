using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Auth;

/// <summary>
/// A bracketed transition qualifier is a grant: a role or a permission of that name satisfies it,
/// and so does the model's admin role name held as either.
/// </summary>
public sealed class StateMachineRoleGateTests
{
    [Theory]
    [InlineData("roles", "orders.approve", true)]
    [InlineData("permissions", "orders.approve", true)]
    [InlineData("permissions", "ORDERS.APPROVE", true)]
    [InlineData("roles", "ops", true)]
    [InlineData("permissions", "ops", true)]
    [InlineData("roles", "clerk", false)]
    [InlineData("permissions", "orders.read", false)]
    public void AQualifier_IsMetByARoleOrAPermission(string claim, string held, bool allowed)
    {
        var context = new Dictionary<string, object?>
        {
            [MetadataKeys.Auth.DefaultUserIdContextKey] = "1",
            [claim] = new[] { held },
        };
        var transition = new StateMachineTransition("submitted", "approved", new[] { "orders.approve" });

        StateMachineRoleGate.CanUseTransition(
                transition, StateMachineRoleGate.BuildIdentity(context), new PolicyEvaluator(), "ops")
            .Should().Be(allowed);
    }
}
