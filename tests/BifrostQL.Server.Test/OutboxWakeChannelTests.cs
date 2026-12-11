using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.TestDb;
using FluentAssertions;
using GraphQL;
using Npgsql;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>:root { outbox-wake-channel }</c> on PostgreSQL: a row committed while the dispatcher waits
/// out a ten-minute idle poll is delivered as soon as the outbox's trigger notifies the channel.
/// </summary>
public sealed class OutboxWakeChannelTests
{
    [SkippableFact]
    public async Task ACommittedRow_WakesTheDispatcher_BeforeItsIdlePoll()
    {
        Skip.If(TestDatabases.MasterConnectionString(TestEngine.Postgres) is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "outbox_wake");
        await ExecAsync(database.ConnectionString,
            """
            CREATE TABLE __outbox (
                id bigserial PRIMARY KEY, aggregate text NOT NULL, op text NOT NULL, payload text NOT NULL,
                tenant text, created_at timestamptz NOT NULL DEFAULT now(), dispatched_at timestamptz,
                attempts int NOT NULL DEFAULT 0, dead boolean NOT NULL DEFAULT false);
            CREATE FUNCTION outbox_notify() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN PERFORM pg_notify('bifrost_outbox', ''); RETURN NULL; END $fn$;
            CREATE TRIGGER outbox_wake AFTER INSERT ON __outbox FOR EACH STATEMENT EXECUTE FUNCTION outbox_notify();
            """);
        var factory = new PostgresDbConnFactory(database.ConnectionString);
        var model = await new DbModelLoader(factory, new MetadataLoader(new[]
        {
            ":root { outbox-table: public.__outbox; outbox-wake-channel: bifrost_outbox }",
        })).LoadAsync();
        var cache = new PathCache<Inputs>();
        cache.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["connFactory"] = factory,
        })));
        var sink = new SignallingSink();
        var dispatcher = new OutboxDispatcher(cache, sink) { PollInterval = TimeSpan.FromMinutes(10) };
        using var stop = new CancellationTokenSource();
        var loop = dispatcher.RunAsync(stop.Token);
        try
        {
            // The first pass drains nothing and starts listening; wait until LISTEN is in place.
            await WaitForListenerAsync(database.ConnectionString);

            await ExecAsync(database.ConnectionString,
                "INSERT INTO __outbox (aggregate, op, payload) VALUES ('app.ping', 'insert', '{}')");

            var delivered = await Task.WhenAny(sink.Delivered.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            delivered.Should().BeSameAs(sink.Delivered.Task, "the notification ends the ten-minute idle wait");
        }
        finally
        {
            stop.Cancel();
            await loop;
        }
    }

    private static async Task WaitForListenerAsync(string connectionString)
    {
        for (var i = 0; i < 300; i++)
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND query ILIKE 'LISTEN%'", conn);
            if ((long)(await cmd.ExecuteScalarAsync())! > 0)
                return;
            await Task.Delay(100);
        }
        throw new Xunit.Sdk.XunitException("the dispatcher never started listening");
    }

    private static async Task ExecAsync(string connectionString, string sql)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class SignallingSink : IEventSink
    {
        public TaskCompletionSource Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            Delivered.TrySetResult();
            return ValueTask.FromResult(EventDeliveryResult.Delivered);
        }
    }
}
