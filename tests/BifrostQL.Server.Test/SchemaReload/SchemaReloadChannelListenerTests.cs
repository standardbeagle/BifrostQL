using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Schema;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// The <c>schema-reload-channel</c> listener against a notification source the test drives:
/// a notification reloads, a lost connection reconnects only after the backoff on the injected
/// clock, and every LISTEN (the first one and each reconnect) reloads once because a
/// notification may have been missed before it. The real
/// PostgreSQL <c>LISTEN</c> runs in <c>SchemaReloadIntegrationTests</c>.
/// </summary>
public sealed class SchemaReloadChannelListenerTests : IAsyncLifetime
{
    private const string Path = "/graphql";

    private readonly FakeNotificationSource _source = new();
    // The database the loader reads: a desktop connection switch points it at another one.
    private FakeNotificationSource? _currentSource;
    private readonly CountingClock _clock = new();
    private PathCache<Inputs> _cache = null!;
    private SchemaReloadChannelListener _listener = null!;
    private int _loads;
    private string? _channel = "bifrost_schema";
    // The database's schema: a migration bumps it, and each load stamps the model it builds.
    private int _schemaVersion = 1;
    // The inputs the latest load built, and the ones the cache serves.
    private Inputs? _lastBuilt;
    private Inputs? _served;
    // When set, every load waits for it: holds a notification-triggered reload in flight.
    private TaskCompletionSource? _loadGate;
    // When set, runs once inside the cache's Published event, after the cache swapped the value in
    // and before the listener's own handler (subscribed later) sees it.
    private Action? _duringPublish;

    public async Task InitializeAsync()
    {
        _cache = new PathCache<Inputs>();
        _cache.AddLoader(Path, async () =>
        {
            Interlocked.Increment(ref _loads);
            if (Volatile.Read(ref _loadGate) is { } gate)
                await gate.Task;
            var inputs = NewInputs(_channel);
            Volatile.Write(ref _lastBuilt, inputs);
            return inputs;
        });
        _cache.Published += (_, inputs) =>
        {
            Volatile.Write(ref _served, inputs);
            Interlocked.Exchange(ref _duringPublish, null)?.Invoke();
        };
        _cache.WasReset += _ => Volatile.Write(ref _served, null);
        var options = new BifrostSchemaReloadOptions
        {
            MinInterval = TimeSpan.Zero,
            // Far beyond the test's wait budget: only the fake clock can end a backoff.
            ReconnectInitialDelay = TimeSpan.FromMinutes(10),
            ReconnectMaxDelay = TimeSpan.FromHours(10),
        };
        var reloader = new BifrostSchemaReloader(_cache, options);
        _listener = new SchemaReloadChannelListener(_cache, reloader, options, _clock);
        await _listener.StartAsync(CancellationToken.None);
        await _cache.GetValueAsync(Path);
    }

    public async Task DisposeAsync()
    {
        await _listener.StopAsync(CancellationToken.None);
        _listener.Dispose();
    }

    private Inputs NewInputs(string? channel)
    {
        var model = Substitute.For<IDbModel>();
        model.GetMetadataValue(MetadataKeys.Model.SchemaReloadChannel).Returns(channel);
        model.Dialect.Returns((ISqlDialect?)null);
        model.Tables.Returns(Array.Empty<IDbTable>());
        model.HiddenTables.Returns(Array.Empty<IDbTable>());
        model.Metadata.Returns(new Dictionary<string, object?>());
        var factory = Substitute.For<IDbConnFactory>();
        factory.NotificationListener.Returns(_currentSource ?? _source);
        return new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model, ["connFactory"] = factory, ["schemaVersion"] = Volatile.Read(ref _schemaVersion),
        });
    }

    [Fact]
    public async Task A_loaded_model_that_declares_a_channel_is_listened_on()
    {
        var connection = await _source.NextConnectionAsync();

        connection.Channel.Should().Be("bifrost_schema");
        _listener.ChannelOf(Path).Should().Be("bifrost_schema");
        await WaitForAsync(() => _loads == 2);
        await Task.Delay(200);
        _loads.Should().Be(2, "the first LISTEN catches up once, and its reload keeps the listen");
        _source.Connections.Should().Be(1);
    }

    [Fact]
    public async Task A_notification_reloads_the_endpoint()
    {
        var connection = await ListeningAsync();

        connection.Notify();

        await WaitForAsync(() => _loads == 3);
    }

    [Fact]
    public async Task A_lost_connection_reconnects_after_the_backoff_and_reloads_once()
    {
        var first = await ListeningAsync();

        first.Drop();
        await WaitForAsync(() => _clock.Timers == 1);
        _clock.Advance(TimeSpan.FromMinutes(9));
        await Task.Delay(200);
        _source.Connections.Should().Be(1, "no reconnect before the backoff elapses");

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _source.NextConnectionAsync();
        await WaitForAsync(() => _loads == 3);
        await Task.Delay(200);
        _loads.Should().Be(3, "one catch-up reload per reconnect");
    }

    [Fact]
    public async Task Failed_reconnects_back_off_exponentially()
    {
        var first = await ListeningAsync();
        _source.FailNextConnects = 1;

        first.Drop();
        await WaitForAsync(() => _clock.Timers == 1);
        _clock.Advance(TimeSpan.FromMinutes(10));
        await WaitForAsync(() => _source.Attempts == 2 && _clock.Timers == 2);
        // The failed attempt doubles the wait to 20 minutes.
        _clock.Advance(TimeSpan.FromMinutes(19));
        await Task.Delay(200);
        _source.Attempts.Should().Be(2);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _source.NextConnectionAsync();
        await WaitForAsync(() => _loads == 3);
    }

    [Fact]
    public async Task A_reload_that_removes_the_channel_stops_listening()
    {
        var connection = await ListeningAsync();
        _channel = null;

        connection.Notify();

        await WaitForAsync(() => _listener.ChannelOf(Path) is null);
        await connection.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_reload_on_the_same_database_keeps_the_running_listen()
    {
        var connection = await ListeningAsync();

        connection.Notify();
        await WaitForAsync(() => _loads == 3);
        await Task.Delay(200);

        _source.Connections.Should().Be(1, "the reloaded model listens on the same database and channel");
        connection.Stopped.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_switch_to_another_database_with_the_same_channel_listens_on_the_new_one()
    {
        // The desktop UI rebinds the connection and resets the cache (BifrostSetupOptions.ResetSchema);
        // the next request loads the new database, whose model declares the same channel name.
        var old = await ListeningAsync();
        var other = new FakeNotificationSource();
        _currentSource = other;
        _cache.Reset(Path);

        await _cache.GetValueAsync(Path);

        var moved = await other.NextConnectionAsync();
        moved.Channel.Should().Be("bifrost_schema");
        await old.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForAsync(() => _loads == 4);
        moved.Notify();
        await WaitForAsync(() => _loads == 5);
    }

    [Fact]
    public async Task A_reset_that_overtakes_a_publish_leaves_nothing_listening()
    {
        // The desktop UI's connection switch can reset the cache after a reload swapped its model
        // in and before the listener handled that publish. The model it carries is retired: a
        // listen started for it holds a connection to the database the user left.
        var connection = await ListeningAsync();
        var overtaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _duringPublish = () =>
        {
            _cache.Reset(Path);
            overtaken.TrySetResult();
        };

        connection.Notify();

        await overtaken.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await connection.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        _listener.ChannelOf(Path).Should().BeNull("the reset retired the model that publish carried");
        _source.Connections.Should().Be(1, "no connection opens for the retired model");

        // Control: a publish that is still served after the reset does listen.
        await _cache.GetValueAsync(Path);
        var again = await _source.NextConnectionAsync();
        again.Channel.Should().Be("bifrost_schema");
        _listener.ChannelOf(Path).Should().Be("bifrost_schema");
    }

    [Fact]
    public async Task A_reset_drops_the_listen_at_once()
    {
        // The desktop UI's connection switch resets the cache. Nothing is published until the next
        // request loads, so without a reset hook the listen (and its connection to the database
        // the user left) stayed open until then, or for good if no request came.
        var connection = await ListeningAsync();

        _cache.Reset(Path);

        await connection.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
        _listener.ChannelOf(Path).Should().BeNull();
        _loads.Should().Be(2, "the reset itself loads nothing");

        // The next load listens again, and its LISTEN catches up once like any other.
        await _cache.GetValueAsync(Path);
        var again = await _source.NextConnectionAsync();
        again.Channel.Should().Be("bifrost_schema");
        await WaitForAsync(() => _loads == 4);
        await Task.Delay(200);
        _loads.Should().Be(4);
    }

    [Fact]
    public async Task A_migration_and_notify_before_the_first_listen_is_caught_up()
    {
        // The model is loaded and published, and only then does the listen connect and run
        // LISTEN. A migration and NOTIFY in that window reach no one, so the first LISTEN must
        // reload once, as a reconnect does, or the stale model is served until the next trigger.
        // A reset gives this endpoint a fresh first listen whose connect-to-LISTEN window the
        // test holds open.
        // Not ListeningAsync: without the fix the fixture's listen never catches up, and the
        // test must still reach its assertion. A catch-up still running at the reset is
        // superseded by it and publishes nothing.
        var initial = await _source.NextConnectionAsync();
        _cache.Reset(Path);
        await initial.Stopped.WaitAsync(TimeSpan.FromSeconds(10));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source.ListenGate = gate;

        await _cache.GetValueAsync(Path);
        await WaitForAsync(() => _source.Connections == 2);
        ServedSchemaVersion().Should().Be(1);
        Interlocked.Increment(ref _schemaVersion);
        _source.Broadcast();
        await Task.Delay(200);
        ServedSchemaVersion().Should().Be(1, "control: the NOTIFY reached no one, LISTEN has not run");

        gate.SetResult();
        await _source.NextConnectionAsync();
        using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while (ServedSchemaVersion() != 2 && !budget.IsCancellationRequested)
                await Task.Delay(10);
        ServedSchemaVersion().Should().Be(2, "the first LISTEN reloads once, catching the migration whose NOTIFY it missed");
    }

    private int ServedSchemaVersion()
        => Volatile.Read(ref _served) is { } inputs ? (int)inputs["schemaVersion"]! : 0;

    [Fact]
    public async Task Ended_listens_release_their_token_sources()
    {
        await _source.NextConnectionAsync();
        _listener.LiveListenTokenSources.Should().Be(1);

        // A reset drops the listen; its loop ends and releases its token source.
        _cache.Reset(Path);
        await WaitForAsync(() => _listener.LiveListenTokenSources == 0);

        // A reload that renames the channel restarts the listen: the old source is released too.
        await _cache.GetValueAsync(Path);
        var connection = await _source.NextConnectionAsync();
        _channel = "bifrost_schema_v2";
        connection.Notify();
        var renamed = await _source.NextConnectionAsync();
        renamed.Channel.Should().Be("bifrost_schema_v2");
        await WaitForAsync(() => _listener.LiveListenTokenSources == 1);
    }

    [Fact]
    public async Task Stop_waits_for_a_reload_a_notification_started()
    {
        var connection = await ListeningAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _loadGate, gate);
        connection.Notify();
        await WaitForAsync(() => _loads == 3);

        var stop = _listener.StopAsync(CancellationToken.None);
        await Task.Delay(200);
        stop.IsCompleted.Should().BeFalse("the reload is still running and the host would dispose what it uses");

        gate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Stop_waits_for_a_running_reload_no_longer_than_the_host_shutdown_allows()
    {
        var connection = await ListeningAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _loadGate, gate);
        try
        {
            connection.Notify();
            await WaitForAsync(() => _loads == 3);
            using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await _listener.StopAsync(shutdown.Token).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            gate.SetResult();
        }
    }

    [Fact]
    public async Task A_host_may_stop_the_listener_again_after_disposing_it()
    {
        // The registrar's hosted-service registration repeats per AddBifrostQL call, and a host
        // stops each one, possibly after the container disposed the shared singleton.
        await _source.NextConnectionAsync();
        await _listener.StopAsync(CancellationToken.None);
        _listener.Dispose();

        var again = async () => await _listener.StopAsync(CancellationToken.None);

        await again.Should().NotThrowAsync();
        _listener.Dispose();
    }

    /// <summary>The first connection, once its LISTEN's catch-up reload has run.</summary>
    private async Task<FakeConnection> ListeningAsync()
    {
        var connection = await _source.NextConnectionAsync();
        // The catch-up reload has loaded and published the model it built.
        await WaitForAsync(() => _loads == 2
                                 && ReferenceEquals(Volatile.Read(ref _served), Volatile.Read(ref _lastBuilt)));
        return connection;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    /// <summary>A fake clock that counts the timers armed on it, so a test advances only once the backoff waits.</summary>
    private sealed class CountingClock : FakeTimeProvider
    {
        private int _timers;
        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Count only after the timer is registered with its due time. Counted first, a test
            // could see the count, Advance, and only then have the timer register, due a whole
            // backoff after the advanced clock, so the next Advance never fires it.
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private sealed class FakeConnection
    {
        private readonly Action _onNotification;
        private readonly TaskCompletionSource _dropped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeConnection(string channel, Action onNotification)
        {
            Channel = channel;
            _onNotification = onNotification;
        }

        public string Channel { get; }
        public Task DroppedTask => _dropped.Task;
        public TaskCompletionSource StoppedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Stopped => StoppedSource.Task;
        public void Notify() => _onNotification();
        public void Drop() => _dropped.TrySetException(new IOException("connection lost"));
    }

    private sealed class FakeNotificationSource : IDbNotificationListener
    {
        private readonly System.Threading.Channels.Channel<FakeConnection> _opened =
            System.Threading.Channels.Channel.CreateUnbounded<FakeConnection>();
        private int _connections;
        private int _attempts;

        public int Connections => Volatile.Read(ref _connections);
        public int Attempts => Volatile.Read(ref _attempts);
        public int FailNextConnects { get; set; }
        // When set, a connection that has opened waits for it before LISTEN runs: holds the
        // connect-to-LISTEN window open, where a NOTIFY reaches no one.
        public TaskCompletionSource? ListenGate { get; set; }
        private readonly List<FakeConnection> _listening = new();

        /// <summary>NOTIFY: reaches only the connections that have run LISTEN, like PostgreSQL.</summary>
        public void Broadcast()
        {
            FakeConnection[] listening;
            lock (_listening)
                listening = _listening.ToArray();
            foreach (var connection in listening)
                connection.Notify();
        }

        public async Task<FakeConnection> NextConnectionAsync()
            => await _opened.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public async Task ListenAsync(
            string channel, Func<Task> onListening, Action onNotification, TimeSpan keepAlive, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            if (FailNextConnects > 0)
            {
                FailNextConnects--;
                throw new IOException("connection refused");
            }
            Interlocked.Increment(ref _connections);
            if (ListenGate is { } gate)
                await gate.Task.WaitAsync(cancellationToken);
            var connection = new FakeConnection(channel, onNotification);
            lock (_listening)
                _listening.Add(connection);
            try
            {
                await onListening();
                _opened.Writer.TryWrite(connection);
                await connection.DroppedTask.WaitAsync(cancellationToken);
            }
            finally
            {
                lock (_listening)
                    _listening.Remove(connection);
                connection.StoppedSource.TrySetResult();
            }
        }
    }
}
