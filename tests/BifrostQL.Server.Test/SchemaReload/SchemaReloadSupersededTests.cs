using System.Net;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// A schema reset (the desktop UI switching connection) that lands while a reload runs retires
/// the settings the reload read, so <see cref="PathCache{T}.ReloadAsync"/> discards the reloaded
/// model. That is not a server fault: the reloader reports it as superseded, logs it at
/// Information (never an Error-level server fault), and the HTTP trigger answers 409
/// <c>{"status":"superseded"}</c> with text that says what happened.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class SchemaReloadSupersededTests
{
    private const string Path = "/graphql";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_reset_during_the_reload_is_reported_as_superseded_and_logged_at_information()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var cache = new PathCache<Inputs>();
        cache.AddLoader(Path, async () =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return new Inputs(new Dictionary<string, object?>());
        });
        await cache.GetValueAsync(Path);

        var sink = new FakeLogger();
        var previous = BifrostErrorSink.Logger;
        BifrostErrorSink.Logger = sink;
        try
        {
            var provider = new FakeLoggerProvider();
            using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(provider));
            var reloader = new BifrostSchemaReloader(cache,
                new BifrostSchemaReloadOptions { MinInterval = TimeSpan.Zero }, loggerFactory: factory);

            var reload = reloader.ReloadAsync();
            await entered.Task.WaitAsync(Bound);
            cache.Reset(Path);
            release.SetResult();
            var result = await reload.WaitAsync(Bound);

            result.Succeeded.Should().BeFalse("nothing was swapped in");
            result.Superseded.Should().BeTrue();
            result.Error.Should().Be(BifrostSchemaReloader.SupersededMessage);
            sink.Collector.GetSnapshot().Should().NotContain(r => r.Level >= LogLevel.Warning,
                "a reset overtaking a reload is not a server fault");
            provider.Collector.GetSnapshot().Should().ContainSingle(r =>
                r.Level == LogLevel.Information && r.Message.Contains("superseded"));
        }
        finally
        {
            BifrostErrorSink.Logger = previous;
        }
    }

    [Fact]
    public async Task The_trigger_answers_409_superseded_when_a_reset_overtakes_the_reload()
    {
        var source = new GatedMetadataSource();
        await using var host = await SchemaReloadHost.StartAsync(
            "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL);",
            new[] { ":root { policy-admin-role: admin }" },
            bifrost: o => o.AddMetadataSources(new[] { source }));
        // The first load runs ungated, so the admin check has a model.
        (await host.ReloadAsync("ops", new[] { "admin" })).Status.Should().Be(HttpStatusCode.OK);

        source.Arm();
        var reload = host.ReloadAsync("ops", new[] { "admin" });
        await source.Entered.WaitAsync(Bound);
        host.Services.GetRequiredService<BifrostSetupOptions>().ResetSchema(host.Services);
        source.Release();
        var (status, body) = await reload.WaitAsync(Bound);

        status.Should().Be(HttpStatusCode.Conflict);
        body.RootElement.GetProperty("status").GetString().Should().Be("superseded");
        body.RootElement.GetProperty("error").GetString().Should().Be(BifrostSchemaReloader.SupersededMessage);
        // The reset's own load serves the next request.
        using var after = await host.QueryAsync("{ items { data { id } } }");
        SchemaReloadHost.AssertNoErrors(after);
    }

    /// <summary>A metadata source whose next load blocks until released, once armed.</summary>
    private sealed class GatedMetadataSource : IMetadataSource
    {
        private TaskCompletionSource? _release;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public int Priority => 100;

        public void Arm() => _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => Interlocked.Exchange(ref _release, null)?.TrySetResult();

        public async Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync()
        {
            var release = Volatile.Read(ref _release);
            if (release is not null)
            {
                _entered.TrySetResult();
                await release.Task;
            }
            return new Dictionary<string, IDictionary<string, object?>>();
        }
    }
}
