using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Ngsql;
using BifrostQL.Server.Hooks;
using BifrostQL.TestDb;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Hooks
{
    /// <summary>
    /// The check of the tables and functions the hooks name, when it first fails: creating the
    /// missing object is enough, without a restart.
    /// </summary>
    public sealed class HookSchemaCheckTests : IAsyncLifetime
    {
        private const string InboxDdl = """
            CREATE TABLE webhook_inbox (
              id bigserial PRIMARY KEY, source text NOT NULL, received_at timestamptz NOT NULL,
              delivery_id text, payload jsonb NOT NULL, processed_at timestamptz, error text,
              UNIQUE (source, delivery_id))
            """;

        private TestDatabase? _db;

        private readonly HookSettings _settings = HookSettings.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hooks:Inbox:Table"] = "public.webhook_inbox",
                ["Hooks:Routes:0:Name"] = "in",
                ["Hooks:Routes:0:Auth"] = "anonymous",
                ["Hooks:Routes:0:Handler"] = "inbox",
                ["Hooks:Routes:1:Name"] = "call",
                ["Hooks:Routes:1:Auth"] = "anonymous",
                ["Hooks:Routes:1:Handler"] = "function",
                ["Hooks:Routes:1:Function"] = "public.on_hook",
            }).Build())!;

        public async ValueTask InitializeAsync()
        {
            if (!TestDatabases.IsConfigured(TestEngine.Postgres))
                return;
            _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "hooks schema check");
            await _db.ExecuteAsync("""
                CREATE FUNCTION on_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
                LANGUAGE sql AS $$ SELECT to_jsonb(key) $$
                """);
        }

        public async ValueTask DisposeAsync()
        {
            if (_db is null)
                return;
            NpgsqlConnection.ClearAllPools();
            await _db.DisposeAsync();
        }

        private static PathCache<Inputs> Endpoint(IDbConnFactory factory)
        {
            var endpoints = new PathCache<Inputs>();
            endpoints.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?> { ["connFactory"] = factory })));
            return endpoints;
        }

        [Fact]
        public async Task An_inbox_table_created_after_a_failed_check_is_found()
        {
            Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
            var hooks = new HookDatabase(_settings, Endpoint(new PostgresDbConnFactory(_db.ConnectionString)), null);
            (await hooks.ResolveAsync(default)).Report.InboxProblem.Should().Be("the table does not exist.");
            await _db.ExecuteAsync(InboxDdl);

            var waited = System.Diagnostics.Stopwatch.StartNew();
            string? problem;
            while ((problem = (await hooks.ResolveAsync(default)).Report.InboxProblem) is not null
                   && waited.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(200);

            problem.Should().BeNull();
        }

        [Fact]
        public async Task A_missing_object_is_looked_for_once_a_second_and_only_by_the_routes_that_need_it()
        {
            Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
            var time = new FakeTimeProvider();
            var hooks = new HookDatabase(_settings, Endpoint(new PostgresDbConnFactory(_db.ConnectionString)), null, time);
            var (inbox, function) = (_settings.Routes[0], _settings.Routes[1]);
            var (_, first) = await hooks.ResolveAsync(inbox, default);
            first.InboxProblem.Should().Be("the table does not exist.");
            await _db.ExecuteAsync(InboxDdl);

            time.Advance(HookDatabase.RecheckInterval - TimeSpan.FromMilliseconds(1));
            (await hooks.ResolveAsync(inbox, default)).Report.Should().BeSameAs(first, "the second is not over");
            time.Advance(TimeSpan.FromMilliseconds(1));
            (await hooks.ResolveAsync(function, default)).Report.Should().BeSameAs(first, "its own function was there");

            var (_, second) = await hooks.ResolveAsync(inbox, default);
            second.InboxProblem.Should().BeNull();
            time.Advance(TimeSpan.FromDays(1));
            (await hooks.ResolveAsync(inbox, default)).Report.Should().BeSameAs(second, "a check that passed stands");
        }

        [Fact]
        public async Task Calls_while_the_database_is_down_share_one_check_a_second_and_are_all_refused()
        {
            var opened = 0;
            var factory = Substitute.For<IDbConnFactory>();
            factory.GetConnection().Returns(_ =>
            {
                Interlocked.Increment(ref opened);
                throw new InvalidOperationException("down");
            });
            var time = new FakeTimeProvider();
            var hooks = new HookDatabase(_settings, Endpoint(factory), null, time);
            async Task RefusedAsync()
                => await FluentActions.Awaiting(() => hooks.ResolveAsync(_settings.Routes[1], default)).Should().ThrowAsync<HookUnavailableException>();

            await RefusedAsync();
            var perCheck = opened;
            perCheck.Should().BePositive("the control: a check opens a connection");
            await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => RefusedAsync()));
            opened.Should().Be(perCheck);

            time.Advance(HookDatabase.RecheckInterval);
            await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => RefusedAsync()));
            opened.Should().Be(2 * perCheck);
        }
    }
}
