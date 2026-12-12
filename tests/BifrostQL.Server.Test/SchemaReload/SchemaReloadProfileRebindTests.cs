using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// Hunt 2, A-25: a schema reload builds its new profile cache off to the side, prebuilding every
/// profile the old cache served, and swaps it in at the end. A profile rebind that lands while the
/// reload runs (the desktop's Apply: the registry is replaced, then the published cache is reset)
/// reset only the cache the swap then retired, so the swapped-in cache served the replaced
/// profile's model until the next reconnect.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class SchemaReloadProfileRebindTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private const string Query = "{ items { data { id name } } }";

    [Fact]
    public async Task A_profile_rebound_while_a_reload_runs_is_served_with_its_new_rules_after_the_swap()
    {
        var gate = new GatedCheck();
        await using var host = await SchemaReloadHost.StartAsync(
            "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL); INSERT INTO items (name) VALUES ('lantern');",
            Array.Empty<string>(),
            services: s => s.AddSingleton<ISchemaReloadCheck>(gate));
        var registry = host.Services.GetRequiredService<BifrostProfileRegistry>();
        registry.Add(new BifrostProfile { Name = "p", Metadata = new[] { "main.items.name { visibility: hidden }" } });

        // The control, and what puts "p" in the cache the reload prebuilds from: the column is hidden.
        using (var hidden = await host.QueryAsync(Query, profile: "p"))
            SchemaReloadHost.HasErrors(hidden).Should().BeTrue("the first rules hide items.name");

        // A reload is parked after it prebuilt "p" (from the rules above) and before its swap.
        gate.Arm();
        var reload = host.Services.GetRequiredService<IBifrostSchemaReloader>().ReloadAsync();
        await gate.Entered.WaitAsync(Bound);

        // The apply lands: the registry is rebound without the rule, and the published cache reset.
        registry.ReplaceAll(new[] { new BifrostProfile { Name = "p" } });
        var published = await host.Services.GetRequiredService<PathCache<Inputs>>().GetValueAsync("/graphql");
        ((ProfileModelCache)published["profileModelCache"]!).Reset();

        gate.Release();
        (await reload.WaitAsync(Bound)).Succeeded.Should().BeTrue();

        // After the swap, "p" is served by its applied rules: the column is back.
        using var shown = await host.QueryAsync(Query, profile: "p");
        SchemaReloadHost.AssertNoErrors(shown);
        shown.RootElement.GetProperty("data").GetProperty("items").GetProperty("data")[0]
            .GetProperty("name").GetString().Should().Be("lantern");
    }

    /// <summary>A reload check that, once armed, parks the reload between its prebuild and its swap.</summary>
    private sealed class GatedCheck : ISchemaReloadCheck
    {
        private TaskCompletionSource? _release;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Arm() => _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => Interlocked.Exchange(ref _release, null)?.TrySetResult();

        public async Task CheckAsync(string endpoint, IDbModel model, CancellationToken cancellationToken)
        {
            var release = Volatile.Read(ref _release);
            if (release is null)
                return;
            _entered.TrySetResult();
            await release.Task;
        }
    }
}
