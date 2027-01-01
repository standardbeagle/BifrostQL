using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The key, value and reason a broken state machine is logged with stay in the log: a client is
/// told only that the configuration is invalid.
/// </summary>
public sealed class StateMachineConfigWireTests
{
    [Fact]
    public async Task ABrokenStateMachine_TellsTheClientNothingOfTheConfiguration()
    {
        Assert.SkipWhen(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync(
            "state_config",
            "CREATE TABLE invoices (id INT PRIMARY KEY, status TEXT NOT NULL)",
            new[] { "public.invoices { state-column: status; initial-state: draft; states: draft,sent; transitions: draft->sendt }" });

        var (_, body) = await host.SendAsync("{ invoices { data { id } } }");

        PostgresGraphQlHost.FirstError(body).GetProperty("message").GetString().Should().Be(
            "The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.");
        body.RootElement.GetRawText().Should().NotContainAny("sendt", "transitions", "states", "status");
    }
}
