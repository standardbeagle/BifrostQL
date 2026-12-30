using BifrostQL.Core.Schema;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using GraphQL;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// The swap and the coalescing, driven through the production <see cref="PathCache{T}"/> and
/// <see cref="BifrostSchemaReloader"/> with a loader the test controls. No database: each
/// loader call returns a fresh <see cref="Inputs"/> stamped with its call number.
/// </summary>
public sealed class SchemaReloadCoalescingTests
{
    private const string Path = "/graphql";

    /// <summary>A loader whose every call blocks until the test releases it.</summary>
    /// <summary>Bounds every await on a reload, so a mutant that strands one fails instead of hanging.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class GatedLoader
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource> _releases = new();
        private int _calls;

        public bool Gate { get; set; } = true;

        public int Calls => Volatile.Read(ref _calls);

        public async Task<Inputs> LoadAsync()
        {
            var call = Interlocked.Increment(ref _calls);
            TaskCompletionSource release;
            lock (_gate)
            {
                release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _releases.Add(release);
            }
            if (Gate)
                await release.Task;
            return new Inputs(new Dictionary<string, object?> { ["call"] = call });
        }

        public void Release(int call)
        {
            lock (_gate)
                _releases[call - 1].TrySetResult();
        }

        public async Task WaitForCallsAsync(int calls)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Calls < calls)
                await Task.Delay(5, timeout.Token);
        }
    }

    private static (PathCache<Inputs> Cache, GatedLoader Loader) NewCache()
    {
        var loader = new GatedLoader();
        var cache = new PathCache<Inputs>();
        cache.AddLoader(Path, loader.LoadAsync);
        return (cache, loader);
    }

    private static int CallOf(Inputs inputs) => (int)inputs["call"]!;

    [Fact]
    public async Task Readers_get_the_old_value_until_the_prepared_value_is_swapped_in()
    {
        var (cache, loader) = NewCache();
        loader.Gate = false;
        (await cache.GetValueAsync(Path)).Should().Match<Inputs>(i => CallOf(i) == 1);

        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishPrepare = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Inputs? previousSeen = null;
        var reload = cache.ReloadAsync(Path, async (previous, fresh) =>
        {
            previousSeen = previous;
            preparing.SetResult();
            await finishPrepare.Task;
        });
        await preparing.Task;

        // The fresh value is loaded but not prepared: nobody may see it yet.
        CallOf(await cache.GetValueAsync(Path).WaitAsync(Bound)).Should().Be(1, "a half-built value is never published");
        CallOf(previousSeen!).Should().Be(1, "prepare sees the value it replaces");

        finishPrepare.SetResult();
        CallOf(await reload.WaitAsync(Bound)).Should().Be(2);
        CallOf(await cache.GetValueAsync(Path).WaitAsync(Bound)).Should().Be(2);
    }

    [Fact]
    public async Task A_failed_prepare_keeps_the_old_value()
    {
        var (cache, loader) = NewCache();
        loader.Gate = false;
        await cache.GetValueAsync(Path);

        var reload = () => cache.ReloadAsync(Path, (_, _) => throw new InvalidOperationException("profile build failed"));

        await reload.Should().ThrowAsync<InvalidOperationException>().WithMessage("profile build failed");
        CallOf(await cache.GetValueAsync(Path).WaitAsync(Bound)).Should().Be(1);
        loader.Calls.Should().Be(2, "the reload ran the loader; only its result was discarded");
    }

    [Fact]
    public async Task A_reset_during_the_reload_discards_the_reloaded_value()
    {
        var (cache, loader) = NewCache();
        loader.Gate = false;
        await cache.GetValueAsync(Path);
        loader.Gate = true;

        var reload = cache.ReloadAsync(Path);
        await loader.WaitForCallsAsync(2);
        cache.Reset(Path);
        loader.Release(2);

        var superseded = () => reload;
        await superseded.Should().ThrowAsync<PathReloadSupersededException>();
        loader.Gate = false;
        CallOf(await cache.GetValueAsync(Path).WaitAsync(Bound)).Should().Be(3, "the reset's own load runs, not the stale reload");
    }

    [Fact]
    public async Task Concurrent_triggers_run_at_most_two_reloads_and_late_callers_get_the_queued_outcome()
    {
        var (cache, loader) = NewCache();
        loader.Gate = false;
        await cache.GetValueAsync(Path);
        loader.Gate = true;
        var reloader = new BifrostSchemaReloader(cache, new BifrostSchemaReloadOptions { MinInterval = TimeSpan.Zero });

        var first = reloader.ReloadAsync();
        await loader.WaitForCallsAsync(2);
        var late = Enumerable.Range(0, 20).Select(_ => reloader.ReloadAsync()).ToArray();

        loader.Release(2);
        (await first.WaitAsync(Bound)).Succeeded.Should().BeTrue();
        // The late callers wait for the queued reload, which reads the schema after they asked.
        await loader.WaitForCallsAsync(3);
        await Task.Delay(100);
        loader.Calls.Should().Be(3, "the 20 late triggers share one queued reload");
        late.Should().OnlyContain(t => !t.IsCompleted, "a caller that arrived mid-reload gets the queued reload's outcome");
        CallOf(await cache.GetValueAsync(Path).WaitAsync(Bound)).Should().Be(2);

        loader.Release(3);
        var results = await Task.WhenAll(late).WaitAsync(Bound);
        results.Should().OnlyContain(r => r.Succeeded);
        CallOf(await cache.GetValueAsync(Path).WaitAsync(Bound)).Should().Be(3);
        reloader.ReloadsStarted.Should().Be(2);
        loader.Calls.Should().Be(3, "one first load plus at most two reloads for 21 triggers");
    }

    [Fact]
    public async Task A_trigger_made_once_the_running_reload_published_joins_the_queued_reload()
    {
        // GitHub #176: a reload publishes before the coalescer takes the queued one, so a caller
        // that saw the new schema can still ask while the queued reload waits. It joins that
        // reload, which has read nothing yet; it does not start a third.
        var (cache, loader) = NewCache();
        loader.Gate = false;
        await cache.GetValueAsync(Path);
        loader.Gate = true;
        var reloader = new BifrostSchemaReloader(cache, new BifrostSchemaReloadOptions { MinInterval = TimeSpan.Zero });
        Task<SchemaReloadResult>? afterPublish = null;
        // Runs on the reloading thread, so the request always lands inside that window.
        cache.Published += (_, _) => afterPublish ??= reloader.ReloadAsync();

        var running = reloader.ReloadAsync();
        await loader.WaitForCallsAsync(2);
        var queued = reloader.ReloadAsync();
        loader.Gate = false;
        loader.Release(2);

        (await running.WaitAsync(Bound)).Succeeded.Should().BeTrue();
        (await queued.WaitAsync(Bound)).Succeeded.Should().BeTrue();
        afterPublish.Should().NotBeNull("the running reload published");
        (await afterPublish!.WaitAsync(Bound)).Succeeded.Should().BeTrue();
        reloader.ReloadsStarted.Should().Be(2, "the late trigger shares the queued reload");
        loader.Calls.Should().Be(3, "one first load plus two reloads");
        CallOf(await cache.GetValueAsync(Path).WaitAsync(Bound)).Should().Be(3);
    }

    [Fact]
    public async Task A_queued_reload_a_reset_overtook_before_it_started_is_superseded_and_publishes_nothing()
    {
        // GitHub #90: a reload asked for before a reset, which starts only after it (here queued
        // behind a running reload; on a busy CI box, a drain waiting for the thread pool), read
        // the settings the reset installed and published a model although nothing had loaded
        // under them. The schema-reload-channel listener's catch-up for a listen the reset
        // dropped did exactly that, and served a migration whose NOTIFY no listen had seen.
        var (cache, loader) = NewCache();
        loader.Gate = false;
        await cache.GetValueAsync(Path);
        loader.Gate = true;
        var published = new List<int>();
        cache.Published += (_, inputs) => { lock (published) published.Add(CallOf(inputs)); };
        var reloader = new BifrostSchemaReloader(cache, new BifrostSchemaReloadOptions { MinInterval = TimeSpan.Zero });

        var running = reloader.ReloadAsync();
        await loader.WaitForCallsAsync(2);
        var queued = reloader.ReloadAsync();
        cache.Reset(Path);
        // Ungated from here, so a queued reload that does read finishes and is seen publishing.
        loader.Gate = false;
        loader.Release(2);

        (await running.WaitAsync(Bound)).Superseded.Should().BeTrue("the reset landed while it ran");
        var result = await queued.WaitAsync(Bound);
        result.Superseded.Should().BeTrue("the reset landed after it was asked for");
        result.Succeeded.Should().BeFalse();
        loader.Calls.Should().Be(2, "a superseded request reads nothing");
        lock (published)
            published.Should().BeEmpty("nothing loaded under the reset's settings yet");

        // Control: a reload asked for after the reset runs and publishes.
        (await reloader.ReloadAsync().WaitAsync(Bound)).Succeeded.Should().BeTrue();
        lock (published)
            published.Should().Equal(3);
    }

    [Fact]
    public async Task A_reload_waiting_for_the_minimum_interval_when_a_reset_lands_is_superseded()
    {
        var (cache, loader) = NewCache();
        loader.Gate = false;
        await cache.GetValueAsync(Path);
        var clock = new CountingClock();
        var reloader = new BifrostSchemaReloader(cache,
            new BifrostSchemaReloadOptions { MinInterval = TimeSpan.FromHours(1) }, clock);
        (await reloader.ReloadAsync().WaitAsync(Bound)).Succeeded.Should().BeTrue();
        loader.Calls.Should().Be(2);

        var published = 0;
        cache.Published += (_, _) => Interlocked.Increment(ref published);

        var waiting = reloader.ReloadAsync();
        await WaitForAsync(() => clock.Timers == 1);
        waiting.IsCompleted.Should().BeFalse("it waits out the minimum interval");
        cache.Reset(Path);
        clock.Advance(TimeSpan.FromHours(1));

        (await waiting.WaitAsync(Bound)).Superseded.Should().BeTrue();
        loader.Calls.Should().Be(2, "the superseded reload read nothing");
        Volatile.Read(ref published).Should().Be(0, "nothing loaded under the reset's settings yet");
    }

    [Fact]
    public async Task Reload_starts_are_spaced_by_the_minimum_interval()
    {
        var (cache, loader) = NewCache();
        loader.Gate = false;
        await cache.GetValueAsync(Path);
        var clock = new CountingClock();
        // Far beyond the test's own wait budget: only the fake clock can release it.
        var reloader = new BifrostSchemaReloader(cache,
            new BifrostSchemaReloadOptions { MinInterval = TimeSpan.FromHours(1) }, clock);

        (await reloader.ReloadAsync()).Succeeded.Should().BeTrue();
        loader.Calls.Should().Be(2);

        var second = reloader.ReloadAsync();
        // Advance only once the reload waits on the clock. A wall-clock pause is not enough: a
        // drain the thread pool starts late can read the clock, see one minute left, and arm its
        // timer only after the second Advance, due a minute after it, so nothing fires it.
        await WaitForAsync(() => clock.Timers == 1);
        loader.Calls.Should().Be(2, "a reload inside the minimum interval waits");
        second.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromMinutes(59));
        await Task.Delay(100);
        loader.Calls.Should().Be(2);

        clock.Advance(TimeSpan.FromMinutes(1));
        (await second.WaitAsync(TimeSpan.FromSeconds(10))).Succeeded.Should().BeTrue();
        loader.Calls.Should().Be(3);
    }

    [Fact]
    public async Task A_failed_reload_keeps_the_old_value_and_reports_the_failure()
    {
        var calls = 0;
        var cache = new PathCache<Inputs>();
        cache.AddLoader(Path, () => Interlocked.Increment(ref calls) == 1
            ? Task.FromResult(new Inputs(new Dictionary<string, object?> { ["call"] = 1 }))
            : Task.FromException<Inputs>(new InvalidOperationException("deadlocked schema read")));
        var first = await cache.GetValueAsync(Path);
        var reloader = new BifrostSchemaReloader(cache, new BifrostSchemaReloadOptions { MinInterval = TimeSpan.Zero });

        var result = await reloader.ReloadAsync();

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(BifrostSchemaReloader.FailedMessage);
        result.Error.Should().NotContain("deadlocked", "the cause stays in the log");
        (await cache.GetValueAsync(Path)).Should().BeSameAs(first);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Bound);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    [Theory]
    [InlineData("/other")]
    [InlineData(null)]
    public void An_endpoint_that_names_no_single_registered_path_is_refused(string? endpoint)
    {
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/a", () => Task.FromResult(new Inputs(new Dictionary<string, object?>())));
        cache.AddLoader("/b", () => Task.FromResult(new Inputs(new Dictionary<string, object?>())));
        var reloader = new BifrostSchemaReloader(cache);

        Action act = () => _ = reloader.ReloadAsync(endpoint);

        act.Should().Throw<ArgumentException>();
    }
}
