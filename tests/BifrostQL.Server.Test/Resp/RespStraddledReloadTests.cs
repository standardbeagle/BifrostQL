using System.Security.Claims;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Resp;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// An MGET across two tables reads each table with its own intent, both built against the
    /// model fetched when the command started. A schema reload that lands between the two reads
    /// makes the second one stale, and the core refuses it with the retryable "schema was
    /// reloaded" condition. RESP answers that with <c>-TRYAGAIN</c> and the fixed reload text,
    /// the retryable error the reload docs promise. Before the fix the funnel read the untagged
    /// refusal as a server fault and answered <c>-ERR internal error</c>.
    /// The reload is real (<see cref="IBifrostSchemaReloader"/>) and so is the executor; a
    /// wrapper only runs the reload after the first table's read, so the interleaving is fixed.
    /// </summary>
    public sealed class RespStraddledReloadTests : IAsyncLifetime
    {
        private const string User = "u";
        private const string Secret = "pw";

        private static readonly string[] SeedSql =
        {
            "CREATE TABLE heroes (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
            "INSERT INTO heroes (id, name) VALUES (1, 'ash')",
            "CREATE TABLE relics (id INTEGER PRIMARY KEY, title TEXT NOT NULL)",
            "INSERT INTO relics (id, title) VALUES (1, 'ember')",
        };

        private RespRealDbHarness _harness = null!;

        public async ValueTask InitializeAsync()
            => _harness = await RespRealDbHarness.StartAsync(nameof(RespStraddledReloadTests), Array.Empty<string>(), SeedSql);

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static ClaimsPrincipal Caller() =>
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, authenticationType: "resp"));

        /// <summary>Runs a real reload once, right after the first read of the command completes.</summary>
        private sealed class ReloadAfterFirstRead : IQueryIntentExecutor
        {
            private readonly IQueryIntentExecutor _inner;
            private readonly IBifrostSchemaReloader _reloader;
            private int _reads;

            public ReloadAfterFirstRead(IQueryIntentExecutor inner, IBifrostSchemaReloader reloader)
            {
                _inner = inner;
                _reloader = reloader;
            }

            public bool Armed { get; set; }

            public Task<IDbModel> GetModelAsync(string? endpoint = null) => _inner.GetModelAsync(endpoint);

            public async Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            {
                var result = await _inner.ExecuteAsync(intent, cancellationToken);
                if (Armed && Interlocked.Increment(ref _reads) == 1)
                    (await _reloader.ReloadAsync()).Succeeded.Should().BeTrue();
                return result;
            }
        }

        private async Task<(RespValue First, RespValue? Second)> MGetTwiceAsync(bool armed)
        {
            var executor = new ReloadAfterFirstRead(
                _harness.Services.GetRequiredService<IQueryIntentExecutor>(),
                _harness.Services.GetRequiredService<IBifrostSchemaReloader>()) { Armed = armed };
            var store = new FakeRespCredentialStore().Add(User, Secret, Caller());
            var options = new RespWireOptions { RequireAuthentication = true, Endpoint = "/graphql", AllowCleartextAuth = true };
            var services = new ServiceCollection()
                .AddSingleton<IQueryIntentExecutor>(executor)
                .AddSingleton(_harness.Services.GetRequiredService<IMutationIntentExecutor>())
                .AddSingleton(options)
                .AddSingleton(RespScanCursorKey.Resolve(options, NullLogger.Instance))
                .BuildServiceProvider();

            await using var fixture = await RespFixture.StartAsync(store, services, options, RespDataHandlers.All());
            await RespWire.AuthenticateAsync(fixture.Client, User, Secret);
            await fixture.Client.SendCommandAsync("MGET", "heroes:1", "relics:1");
            var first = (await fixture.Client.ReadReplyAsync())!;
            // The same session, sent again after the reload: it runs on the new model.
            await fixture.Client.SendCommandAsync("MGET", "heroes:1", "relics:1");
            var second = await fixture.Client.ReadReplyAsync();
            return (first, second);
        }

        private static List<string?> Bulks(RespValue reply)
            => reply.Should().BeOfType<RespArray>().Which.Items!
                .Select(v => v is RespBulkString { Value: { } b } ? Encoding.UTF8.GetString(b) : null).ToList();

        [Fact]
        public async Task A_reload_between_the_two_tables_of_one_mget_answers_tryagain_and_the_retry_succeeds()
        {
            var (first, retry) = await MGetTwiceAsync(armed: true);

            var error = first.Should().BeOfType<RespError>().Which.Message;
            error.Should().Be("TRYAGAIN " + QueryIntentExecutor.StaleModelMessage);
            error.Should().NotStartWith("ERR", "a refusal the caller may retry is not a server fault");

            var rows = Bulks(retry!);
            rows.Should().HaveCount(2);
            rows[0].Should().Contain("\"ash\"");
            rows[1].Should().Contain("\"ember\"");
        }

        [Fact]
        public async Task Control_without_a_reload_the_same_mget_serves_both_tables()
        {
            var (first, _) = await MGetTwiceAsync(armed: false);
            var rows = Bulks(first);
            rows[0].Should().Contain("\"ash\"");
            rows[1].Should().Contain("\"ember\"");
        }
    }
}
