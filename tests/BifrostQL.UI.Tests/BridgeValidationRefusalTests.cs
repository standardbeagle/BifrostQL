using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.VisualQuery;
using BifrostQL.Core.Resolvers;
using BifrostQL.Sqlite;
using BifrostQL.UI.NativeBridge;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// UI review R1-25: the query builder's own refusals ("Query must include at least one table.",
/// tables with no join path) came back from <c>/_bridge/build-sql</c> and <c>build-and-exec</c>
/// as HTTP 500, logged at Error, and showed as console errors: BridgeFailure counted only a
/// database's or a parser's refusal as the caller's. BifrostQL's own refusal is the caller's too
/// (400, Debug); one wrapping a driver fault stays the server's.
/// </summary>
public sealed class BridgeValidationRefusalTests
{
    private sealed class Unreachable() : DbException("could not connect to server");

    [Fact]
    public async Task A_query_builder_spec_with_no_table_is_the_callers_error_logged_at_debug()
    {
        var logger = new FakeLogger<BridgeDispatcher>();
        var dispatcher = new BridgeDispatcher(_ => { }, jsonOptions: null, logger: logger);
        // The handlers' own two steps (VisualQueryBridgeHandlers.BuildSqlAsync) on a real model.
        dispatcher.Register("build-sql", (payload, _) =>
            Task.FromResult<object?>(VisualQueryBuilder.Build(VisualQueryBridge.Parse(payload), new DbModel(), SqliteDialect.Instance)));

        using var spec = JsonDocument.Parse("""{"tables":[],"columns":[],"joins":[]}""");
        var (found, _, error) = await dispatcher.InvokeAsync("build-sql", spec.RootElement, CancellationToken.None);

        found.Should().BeTrue();
        error!.Message.Should().Be("Query must include at least one table.");
        error.ClientCaused.Should().BeTrue("HttpBridgeEndpoint answers a client-caused failure 400, any other 500");
        var entries = logger.Collector.GetSnapshot();
        entries.Should().ContainSingle(e => e.Level == LogLevel.Debug && e.Message.Contains("at least one table"));
        entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public void A_bifrost_error_wrapping_a_driver_fault_stays_the_servers()
    {
        // Control: the classification reads the cause, not the wrapper.
        BridgeFailure.From(new BifrostExecutionError("A database error occurred.", new Unreachable()))
            .ClientCaused.Should().BeFalse();
    }
}
