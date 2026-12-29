using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Ngsql;
using BifrostQL.Server.Hooks;
using BifrostQL.TestDb;
using FluentAssertions;
using GraphQL;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace BifrostQL.Server.Test.Hooks
{
    /// <summary>
    /// The database ended the sessions of the server's pooled connections. The next delivery must
    /// still be stored, once: a sender that does not retry would lose the event.
    /// </summary>
    [Collection(DeadPostgresPoolCollection.Name)]
    public sealed class HookDeadConnectionTests : IAsyncLifetime
    {
        private TestDatabase? _db;
        private HookSettings _settings = null!;

        public async ValueTask InitializeAsync()
        {
            if (!TestDatabases.IsConfigured(TestEngine.Postgres))
                return;
            _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "hooks dead pool");
            await _db.ExecuteAsync("""
                CREATE TABLE webhook_inbox (
                  id bigserial PRIMARY KEY, source text NOT NULL, received_at timestamptz NOT NULL,
                  delivery_id text, payload jsonb NOT NULL, processed_at timestamptz, error text,
                  UNIQUE (source, delivery_id));
                CREATE TABLE hook_writes (key text NOT NULL);
                CREATE FUNCTION on_hook(key text, headers jsonb, body text, caller jsonb) RETURNS jsonb
                LANGUAGE sql AS $$ INSERT INTO hook_writes VALUES (key) RETURNING to_jsonb(key) $$;
                CREATE FUNCTION on_hook_resume(key text, context jsonb) RETURNS jsonb
                LANGUAGE sql AS $$ INSERT INTO hook_writes VALUES (key) RETURNING to_jsonb(key) $$;
                """);
            _settings = HookSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hooks:Inbox:Table"] = "public.webhook_inbox",
                ["Hooks:Routes:0:Name"] = "inbox",
                ["Hooks:Routes:0:Auth"] = "anonymous",
                ["Hooks:Routes:0:Handler"] = "inbox",
                ["Hooks:Routes:1:Name"] = "call",
                ["Hooks:Routes:1:Auth"] = "anonymous",
                ["Hooks:Routes:1:Handler"] = "function",
                ["Hooks:Routes:1:Function"] = "public.on_hook",
            }).Build())!;
        }

        public async ValueTask DisposeAsync()
        {
            if (_db is null)
                return;
            NpgsqlConnection.ClearAllPools();
            await _db.DisposeAsync();
        }

        /// <summary>Control: the pool does hand out what the kill left in it.</summary>
        [Fact]
        public async Task The_pool_hands_out_a_dead_connection()
        {
            Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
            await DeadPostgresPool.FillAndKillAsync(_db);

            var count = () => CountAsync("hook_writes");

            await count.Should().ThrowAsync<NpgsqlException>();
        }

        [Fact]
        public async Task The_startup_check_runs()
        {
            Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
            await DeadPostgresPool.FillAndKillAsync(_db);

            var (_, report) = await Database().ResolveAsync(default);

            report.InboxProblem.Should().BeNull();
            report.Functions["call"].Problem.Should().BeNull();
        }

        [Fact]
        public async Task A_delivery_is_stored_once()
        {
            Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
            var hooks = Database();
            var (factory, report) = await hooks.ResolveAsync(default);
            await DeadPostgresPool.FillAndKillAsync(_db);

            // No delivery id, so a second insert would be a second row.
            (await hooks.InsertInboxAsync(factory, report, _settings.Routes[0], null, "{}", true, null, default)).Should().BeTrue();

            (await CountAsync("webhook_inbox")).Should().Be(1);
        }

        [Fact]
        public async Task The_routes_function_runs_once()
        {
            Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
            var hooks = Database();
            var (factory, report) = await hooks.ResolveAsync(default);
            await DeadPostgresPool.FillAndKillAsync(_db);

            await using (var call = await hooks.CallFunctionAsync(factory, report.Functions["call"].FunctionSql!,
                             _settings.Routes[1], "k-1", "{}", "", null, default))
            {
                call.Result.Should().Be("\"k-1\"");
                await call.CommitAsync(default);
            }

            (await CountAsync("hook_writes")).Should().Be(1);
        }

        [Fact]
        public async Task The_resume_function_runs_once()
        {
            Assert.SkipWhen(_db is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
            var hooks = Database();
            var (factory, report) = await hooks.ResolveAsync(default);
            await DeadPostgresPool.FillAndKillAsync(_db);

            (await hooks.ResumeAsync(factory, report.Functions["call"].ResumeSql!, _settings.Routes[1], "k-2", "{}", default))
                .Should().Be("\"k-2\"");

            (await CountAsync("hook_writes")).Should().Be(1);
        }

        private HookDatabase Database()
        {
            var endpoints = new PathCache<Inputs>();
            endpoints.AddLoader("/graphql", () => Task.FromResult(new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new PostgresDbConnFactory(_db!.ConnectionString),
            })));
            return new HookDatabase(_settings, endpoints, null);
        }

        private async Task<long> CountAsync(string table)
        {
            await using var connection = (NpgsqlConnection)_db!.CreateConnection();
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM {table}", connection);
            return (long)(await command.ExecuteScalarAsync())!;
        }
    }
}
