using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test.SqlServer;

/// <summary>
/// SQL Server's default collation reads <c>PAID</c> as <c>paid</c>, so a write in another casing
/// looks right to the server: what the column holds is the spelling <c>states</c> declares.
/// </summary>
public sealed class SqlServerStateSpellingTests
{
    [Fact]
    public async Task AStateSentInAnotherCasing_IsStoredAsDeclared()
    {
        Assert.SkipWhen(!SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync(
            "state_spelling",
            new[]
            {
                "CREATE TABLE dbo.invoices (id INT PRIMARY KEY, status NVARCHAR(20) NOT NULL)",
                "INSERT INTO dbo.invoices VALUES (1, 'paid'), (2, 'PAID')",
            },
            new[] { "dbo.invoices { state-column: status; initial-state: draft; states: draft,paid; transitions: draft->paid[cashier] }" });

        foreach (var mutation in new[]
        {
            "mutation { invoices(update: { id: 1, status: \"PAID\" }) }",
            "mutation { invoices(update: { id: 2, status: \"paid\" }) }",
            "mutation { invoices(insert: { id: 3, status: \"DRAFT\" }) }",
        })
        {
            using var reply = await host.PostAsync(mutation);
            reply.RootElement.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());
        }

        (await host.ScalarAsync("SELECT STRING_AGG(status, ',') WITHIN GROUP (ORDER BY id) FROM dbo.invoices"))
            .Should().Be("paid,paid,draft");
    }
}
