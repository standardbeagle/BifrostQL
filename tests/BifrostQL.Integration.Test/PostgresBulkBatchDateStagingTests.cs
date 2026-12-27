using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A <c>date</c> column is published as a GraphQL String, so its value reaches the bulk batch
/// path as text. Binary COPY refused text for a date column, and the chunked load's text
/// parameters are refused for one too ("column is of type date but expression is of type text"),
/// so every bulk-sized batch on a table with a date column logged "Bulk batch staging failed" and
/// ran on the per-row path. The staging stream now converts the canonical <c>yyyy-MM-dd</c> form,
/// as it does a canonical uuid; any other text is left to the chunked load. The control that the
/// warning is still produced when staging really fails is
/// <c>PostgresBulkBatchChunkedStagingTests.A_label_the_enum_lacks_still_falls_back_and_names_its_action</c>.
/// </summary>
public sealed class PostgresBulkBatchDateStagingTests : IAsyncLifetime
{
    private PostgresGraphQlHost? _host;
    private readonly CapturingLoggerProvider _logs = new();

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync(
            "bulk_batch_date_staging",
            "CREATE TABLE fills (id INT PRIMARY KEY, trade_day DATE NOT NULL, quantity INT NOT NULL);",
            new[] { "public.fills { bulk-batch-threshold: 50 }" },
            services: s => s.AddSingleton<ILoggerProvider>(_logs));
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task A_bulk_sized_batch_with_a_date_column_stages_without_falling_back()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 55)
            .Select(i => $"{{ insert: {{ id: {i}, trade_day: \"2026-03-{1 + i % 28:00}\", quantity: {i} }} }}");

        var reply = await _host!.PostAsync($"mutation {{ fills_batch(actions: [{string.Join(", ", actions)}]) }}");

        PostgresGraphQlHost.AssertNoErrors(reply);
        (await _host.CountAsync("SELECT count(*) FROM fills WHERE trade_day = DATE '2026-03-01' + ((id % 28)) AND quantity = id")).Should().Be(55);
        _logs.Lines.Where(l => l.Category == "BifrostQL.BulkBatch").Select(l => l.Message)
            .Should().NotContain(m => m.Contains("staging failed", StringComparison.Ordinal), "the date column stages by binary COPY");
    }
}
