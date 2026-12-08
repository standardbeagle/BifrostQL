using BifrostQL.Core.Schema;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// UI-029: the deferred-outbox release loop runs on every host and resolves the first endpoint
/// every 5 s. On a host started without a connection (the desktop UI before the user connects)
/// it logged "Deferred outbox release pass failed" at Error with a stack trace on every pass.
/// It idles at Debug instead; any other failure stays an Error.
/// </summary>
public sealed class DeferredOutboxReleaseLoopTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectionNotConfigured_Idles_OtherFailure_StillLogsError(bool notConfigured)
    {
        using var cts = new CancellationTokenSource();
        var paths = new PathCache<Inputs>();
        paths.AddLoader("/graphql", () =>
        {
            cts.Cancel();
            throw notConfigured ? new ConnectionNotConfiguredException() : new InvalidOperationException("boom");
        });
        var logger = new FakeLogger<DeferredOutboxReleaseLoopTests>();

        // The retry delay observes the cancelled token and ends the loop; DetachedLoopHostedService
        // treats that escape as a clean stop.
        var run = () => DeferredOutboxReleaseLoop.RunAsync(paths, logger, cts.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();

        var snapshot = logger.Collector.GetSnapshot();
        if (notConfigured)
        {
            snapshot.Should().NotContain(e => e.Level >= LogLevel.Warning);
            snapshot.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("no database connection configured"));
        }
        else
        {
            snapshot.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Deferred outbox release pass failed"));
        }
    }
}
