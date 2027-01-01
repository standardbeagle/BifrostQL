using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Schema;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// A deferred-connection host (started without a connection string, e.g. the desktop UI
/// before the user connects) makes the PathCache loader throw
/// <see cref="ConnectionNotConfiguredException"/>. The dispatcher must treat that as
/// "idle until connected" — never as a drain failure spammed at error level every pass.
/// Any other loader exception must still surface as an error (fail-safe logging intact).
/// </summary>
public sealed class OutboxDeferredConnectionTests
{
    [Fact]
    public async Task ConnectionNotConfigured_IdlesWithoutErrorLog()
    {
        // Arrange: a loader that reports deferred-connection mode, and cancels after the
        // first pass so the loop exits deterministically.
        var cts = new CancellationTokenSource();
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader("/graphql", () =>
        {
            cts.Cancel();
            throw new ConnectionNotConfiguredException();
        });
        var logger = new FakeLogger<OutboxDispatcher>();
        var dispatcher = new OutboxDispatcher(pathCache, sink: null, jitter: () => 0.0, logger: logger);

        // Act
        await dispatcher.RunAsync(cts.Token);

        // Assert: quiet — at most debug chatter, no error-level "drain pass failed" spam.
        logger.Collector.GetSnapshot().Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// UI-029: the retention purge loop runs on every host and resolves the endpoint each pass.
    /// Before a connection exists it logged "Retention purge pass failed" at Error with a stack
    /// trace on every pass. It idles at Debug instead; any other failure stays an Error.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetentionPurge_ConnectionNotConfigured_Idles_OtherFailure_StillLogsError(bool notConfigured)
    {
        var cts = new CancellationTokenSource();
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader("/graphql", () =>
        {
            cts.Cancel();
            throw notConfigured ? new ConnectionNotConfiguredException() : new InvalidOperationException("boom");
        });
        var logger = new FakeLogger<BifrostQL.Core.Modules.Retention.RetentionPurgeEngine>();
        var engine = new BifrostQL.Core.Modules.Retention.RetentionPurgeEngine(
            NSubstitute.Substitute.For<BifrostQL.Core.Resolvers.IQueryIntentExecutor>(),
            NSubstitute.Substitute.For<BifrostQL.Core.Resolvers.IMutationIntentExecutor>(),
            pathCache, logger: logger, pollInterval: TimeSpan.FromMilliseconds(10));

        await engine.RunAsync(cts.Token);

        var snapshot = logger.Collector.GetSnapshot();
        if (notConfigured)
        {
            snapshot.Should().NotContain(e => e.Level >= LogLevel.Warning);
            snapshot.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("no database connection configured"));
        }
        else
        {
            snapshot.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Retention purge pass failed"));
        }
    }

    [Fact]
    public async Task OtherLoaderFailure_StillLogsError()
    {
        // Arrange: any other resolution failure must keep the fail-safe error log.
        using var cts = new CancellationTokenSource();
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader("/graphql", () =>
        {
            cts.Cancel();
            throw new InvalidOperationException("boom");
        });
        var logger = new FakeLogger<OutboxDispatcher>();
        var dispatcher = new OutboxDispatcher(pathCache, sink: null, jitter: () => 0.0, logger: logger);

        // Act
        await dispatcher.RunAsync(cts.Token);

        // Assert
        logger.Collector.GetSnapshot().Should().Contain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task ModelLoadFailure_IsLoggedOncePerStreak_NotAsADrainFailure()
    {
        // A host with no CDC whose endpoint model fails to load (here: no database provider
        // registered) used to log "drain pass failed" at Error on every 5 s pass. The cause is
        // logged once, under its own message, and later passes retry quietly.
        var passes = 0;
        var pathCache = new PathCache<Inputs>();
        // The loop stops after its third failing pass, not after a wall-clock budget: CI's runner
        // once spent a whole 400 ms budget on the first pass. The 30 s cancel only ends a hung loop.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        pathCache.AddLoader("/graphql", () =>
        {
            if (Interlocked.Increment(ref passes) >= 3)
                cts.Cancel();
            throw new InvalidOperationException("No factory registered for provider 'SqlServer'.");
        });
        var logger = new FakeLogger<OutboxDispatcher>();
        var dispatcher = new OutboxDispatcher(pathCache, sink: null, jitter: () => 0.0, logger: logger)
        {
            PollInterval = TimeSpan.FromMilliseconds(10),
        };

        await dispatcher.RunAsync(cts.Token);

        passes.Should().BeGreaterThan(1, "the loop must retry for the once-per-streak claim to mean anything");
        var errors =logger.Collector.GetSnapshot().Where(e => e.Level >= LogLevel.Warning).ToList();
        errors.Should().ContainSingle("the failing load is reported once per streak, not every pass")
            .Which.Message.Should().Contain("could not load the endpoint's model")
            .And.NotContain("drain pass failed");
        errors[0].Exception.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task MultiEndpointHost_WarnsThatOnlyTheFirstEndpointByPathIsDrained()
    {
        // CDC is single-endpoint (dispatcher and webhook-secret resolution both read the
        // first endpoint by path, not by registration). In a multi-database host the other outboxes are
        // silently never drained — the same silent-first hazard the HTTP and binary
        // transports refuse — so the dispatcher must at least surface it to the operator.
        var cts = new CancellationTokenSource();
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader("/b", () => throw new ConnectionNotConfiguredException());
        pathCache.AddLoader("/a", () =>
        {
            cts.Cancel();
            throw new ConnectionNotConfiguredException();
        });
        var logger = new FakeLogger<OutboxDispatcher>();
        var dispatcher = new OutboxDispatcher(pathCache, sink: null, jitter: () => 0.0, logger: logger);

        await dispatcher.RunAsync(cts.Token);

        logger.Collector.GetSnapshot().Where(e => e.Level == LogLevel.Warning && e.Message.Contains("single endpoint"))
            .Should().ContainSingle("a multi-DB host must be told CDC drains only the first endpoint by path")
            .Which.Message.Should().Contain("'/a'").And.NotContain("first registered");
    }
}
