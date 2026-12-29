using BifrostQL.Core.Auth;
using BifrostQL.Core.Modules;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Server;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A bracketed transition qualifier (<c>submitted->approved[orders.approve]</c>) is satisfied by a
/// role or by a permission an <see cref="IGrantResolver"/> grants, exactly like a
/// <c>policy-actions</c> bracket. The gate read the <c>roles</c> claim alone, so a host that
/// resolves its capabilities per request could never unlock an edge.
/// </summary>
public sealed class StateMachineGrantGateTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE orders (id INT PRIMARY KEY, status TEXT NOT NULL DEFAULT 'draft');
        INSERT INTO orders VALUES (1, 'submitted'), (2, 'submitted');
        """;

    private static readonly string[] Metadata =
    {
        ":root { policy-admin-role: ops }",
        "public.orders { state-column: status; initial-state: draft; states: draft,submitted,approved; "
        + "transitions: draft->submitted|submitted->approved[orders.approve] }",
    };

    private const string Approve = """mutation { orders(update: { id: 1, status: "approved" }) }""";

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("transition_grants", Ddl, Metadata,
            services: s => s.AddBifrostGrantResolver<ApproverGrants>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task A_caller_holding_the_qualifier_as_a_resolved_grant_takes_the_transition()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync(Approve, "approver"));

        (await StatusOf(1)).Should().Be("approved");
        (await StatusOf(2)).Should().Be("submitted");
    }

    [Fact]
    public async Task A_caller_holding_neither_is_refused_with_the_generic_message()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // This caller does hold a resolved grant, only not the one the edge names.
        var reply = await _host!.PostAsync(Approve, "clerk", "staff");

        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString()
            .Should().Be(StateMachineMutationTransformer.InvalidTransitionMessage);
        (await StatusOf(1)).Should().Be("submitted");
    }

    [Theory]
    [InlineData("orders.approve")]
    [InlineData("ops")]
    public async Task A_role_holder_and_the_admin_role_still_take_it(string role)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync(Approve, "someone", role));

        (await StatusOf(1)).Should().Be("approved");
    }

    [Theory]
    [InlineData("approver", true)]
    [InlineData("clerk", false)]
    public async Task Available_transitions_offer_the_edge_to_the_grant_holder_only(string user, bool offered)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync("{ orders(_primaryKey: [\"1\"]) { data { _availableTransitions } } }", user);

        PostgresGraphQlHost.AssertNoErrors(reply);
        var row = reply.RootElement.GetProperty("data").GetProperty("orders").GetProperty("data")[0];
        row.GetProperty("_availableTransitions").EnumerateArray().Select(e => e.GetString())
            .Should().Equal(offered ? new[] { "approved" } : Array.Empty<string>());
    }

    private async Task<string?> StatusOf(int id)
        => (await _host!.RowsAsync($"SELECT status FROM orders WHERE id = {id}")).Single()["status"];

    private sealed class ApproverGrants : IGrantResolver
    {
        public ValueTask<IReadOnlyCollection<string>> ResolveAsync(AppIdentity identity, CancellationToken ct)
            => ValueTask.FromResult<IReadOnlyCollection<string>>(
                identity.Id == "approver" ? new[] { "orders.approve" } : new[] { "orders.read" });
    }
}
