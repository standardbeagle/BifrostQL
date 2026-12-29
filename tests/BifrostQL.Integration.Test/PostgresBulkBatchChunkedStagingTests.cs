using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test;

/// <summary>
/// When binary COPY cannot stage a batch (here a date the stream leaves as text because it is
/// not in the canonical form), the bulk path loads the staging table with chunked parameterized
/// INSERTs. Those bound every value without a cast, so an enum or date column received a text
/// parameter, which PostgreSQL refuses ("column is of type ... but expression is of type text"),
/// and a valid batch ended on the per-row path with a "Bulk batch staging failed" warning. Each
/// placeholder is now cast to its column's type, as the per-row path's are.
/// </summary>
public sealed class PostgresBulkBatchChunkedStagingTests : IAsyncLifetime
{
    private PostgresGraphQlHost? _host;
    private readonly CapturingLoggerProvider _logs = new();

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync(
            "bulk_batch_chunked_staging",
            """
            CREATE TYPE fill_side AS ENUM ('buy', 'sell');
            CREATE TABLE fills (id INT PRIMARY KEY, side fill_side NOT NULL, trade_day DATE NOT NULL, quantity INT NOT NULL);
            """,
            // server-validation off on side: its native enum labels would otherwise refuse "hold"
            // before the batch is staged, and the control below needs PostgreSQL to refuse it.
            new[] { "public.fills { bulk-batch-threshold: 50 }", "public.fills.side { server-validation: off }" },
            services: s => s.AddSingleton<ILoggerProvider>(_logs));
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task A_batch_the_stream_cannot_stage_loads_enum_and_date_columns_in_chunks()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        // Action 7's date is not yyyy-MM-dd, so binary COPY refuses the batch and the chunked
        // load runs; every side label and every date is valid for PostgreSQL.
        var actions = Enumerable.Range(1, 55)
            .Select(i => $"{{ insert: {{ id: {i}, side: \"{(i % 2 == 0 ? "buy" : "sell")}\", trade_day: \"{(i == 7 ? "2026-3-5" : "2026-03-05")}\", quantity: {i} }} }}");

        var reply = await _host!.PostAsync($"mutation {{ fills_batch(actions: [{string.Join(", ", actions)}]) }}");

        PostgresGraphQlHost.AssertNoErrors(reply);
        (await _host.CountAsync("SELECT count(*) FROM fills WHERE trade_day = DATE '2026-03-05' AND side = (CASE WHEN id % 2 = 0 THEN 'buy' ELSE 'sell' END)::fill_side")).Should().Be(55);
        var bulkLines = _logs.Lines.Where(l => l.Category == "BifrostQL.BulkBatch").Select(l => l.Message).ToList();
        bulkLines.Should().NotContain(m => m.StartsWith("Bulk batch fast path skipped for fills:", StringComparison.Ordinal),
            "control: the batch is eligible for the bulk path");
        bulkLines.Should().NotContain(m => m.Contains("staging failed", StringComparison.Ordinal),
            "the chunked load binds the enum and date values to their column types");
    }

    [Fact]
    public async Task A_label_the_enum_lacks_still_falls_back_and_names_its_action()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var actions = Enumerable.Range(1, 55)
            .Select(i => $"{{ insert: {{ id: {i}, side: \"{(i == 31 ? "hold" : "buy")}\", trade_day: \"2026-03-05\", quantity: {i} }} }}");

        var reply = await _host!.PostAsync($"mutation {{ fills_batch(actions: [{string.Join(", ", actions)}]) }}");

        var error = reply.RootElement.GetProperty("errors")[0];
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(30);
        (await _host.CountAsync("SELECT count(*) FROM fills")).Should().Be(0, "the batch is atomic");
        _logs.Lines.Where(l => l.Category == "BifrostQL.BulkBatch").Select(l => l.Message)
            .Should().Contain(m => m.Contains("staging failed", StringComparison.Ordinal),
                "control: a value PostgreSQL refuses still fails staging, so the warning the other facts rule out is produced");
    }
}
