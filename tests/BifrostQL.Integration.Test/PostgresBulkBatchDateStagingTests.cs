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
/// as it does a canonical uuid; any other text still falls back and the per-row path decides.
/// </summary>
public sealed class PostgresBulkBatchDateStagingTests : IAsyncLifetime
{
    private PostgresGraphQlHost? _host;
    private readonly CapturingLoggerProvider _logs = new();

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync(
            "bulk_batch_date_staging",
            "CREATE TABLE fills (id INT PRIMARY KEY, trade_day DATE NOT NULL, quantity INT NOT NULL);",
            new[] { "public.fills { bulk-batch-threshold: 50 }" },
            services: s => s.AddSingleton<ILoggerProvider>(_logs));
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [SkippableFact]
    public async Task A_bulk_sized_batch_with_a_date_column_stages_without_falling_back()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 55)
            .Select(i => $"{{ insert: {{ id: {i}, trade_day: \"2026-03-{1 + i % 28:00}\", quantity: {i} }} }}");

        var reply = await _host!.PostAsync($"mutation {{ fills_batch(actions: [{string.Join(", ", actions)}]) }}");

        PostgresGraphQlHost.AssertNoErrors(reply);
        (await _host.CountAsync("SELECT count(*) FROM fills WHERE trade_day = DATE '2026-03-01' + ((id % 28)) AND quantity = id")).Should().Be(55);
        _logs.Lines.Where(l => l.Category == "BifrostQL.BulkBatch").Select(l => l.Message)
            .Should().NotContain(m => m.Contains("staging failed", StringComparison.Ordinal), "the date column stages by binary COPY");
    }

    [SkippableFact]
    public async Task A_date_in_another_form_still_writes_through_the_fallback()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        // "2026-3-5" is not the canonical form: the stream leaves it as text and the batch falls
        // back to the per-row path, where PostgreSQL reads it as 5 March.
        var actions = Enumerable.Range(1, 55)
            .Select(i => $"{{ insert: {{ id: {i}, trade_day: \"{(i == 7 ? "2026-3-5" : "2026-03-05")}\", quantity: {i} }} }}");

        var reply = await _host!.PostAsync($"mutation {{ fills_batch(actions: [{string.Join(", ", actions)}]) }}");

        PostgresGraphQlHost.AssertNoErrors(reply);
        (await _host.CountAsync("SELECT count(*) FROM fills WHERE trade_day = DATE '2026-03-05'")).Should().Be(55);
        _logs.Lines.Select(l => l.Message).Should().Contain(m => m.Contains("staging failed", StringComparison.Ordinal),
            "control: a non-canonical date is not converted, so the warning the fix removes is still produced");
    }
}
