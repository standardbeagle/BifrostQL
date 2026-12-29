using System.Security.Claims;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Test.SchemaReload;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Pgwire
{
    /// <summary>
    /// A pgwire statement that a schema reload overtook (translated against the model the
    /// endpoint served, refused by the executor because a reload swapped models before it ran)
    /// answers SQLSTATE 40001 serialization_failure with the fixed reload text: the class drivers
    /// and ORMs already retry, and the session stays usable, so sending the statement again runs
    /// it on the new model. Before the fix the untagged refusal fell to XX000 "internal error".
    /// </summary>
    public sealed class PgStraddledReloadTests : IAsyncLifetime
    {
        private StaleReadHost _host = null!;

        public async ValueTask InitializeAsync()
            => _host = await StaleReadHost.StartAsync(nameof(PgStraddledReloadTests), Array.Empty<string>(), new[]
            {
                "CREATE TABLE heroes (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
                "INSERT INTO heroes (id, name) VALUES (1, 'ash'), (2, 'brim')",
            });

        public async ValueTask DisposeAsync() => await _host.DisposeAsync();

        private static ClaimsPrincipal Caller() =>
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, authenticationType: "pg"));

        private Task<SimpleQueryResult> Query(string sql)
            => PgWireLoopback.RunAsync(_host.Reads, Caller(), sql, StaleReadHost.EndpointPath, TimeSpan.FromSeconds(20));

        [Fact]
        public async Task A_statement_a_reload_overtook_answers_40001_with_the_reload_text()
        {
            _host.Reads.Arm();
            var stale = await Query("SELECT id, name FROM heroes");

            _host.Reads.Reloads.Should().Be(1, "the reload really landed between translation and execution");
            stale.ErrorSqlState.Should().Be("40001", "a retryable class, not XX000 internal_error");
            stale.ErrorMessage.Should().Be(QueryIntentExecutor.StaleModelMessage);
            stale.Rows.Should().BeEmpty();

            var retry = await Query("SELECT id, name FROM heroes");
            retry.HasError.Should().BeFalse(retry.ErrorMessage);
            retry.Rows.Select(r => r[1]).Should().Equal("ash", "brim");
        }
    }
}
