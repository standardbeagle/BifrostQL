using System.Security.Claims;
using BifrostQL.Server.Test.SchemaReload;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Pgwire
{
    /// <summary>
    /// A statement the backing database refuses (here: the model still names a column the
    /// database dropped, as between a migration and its reload) answers HV000 fdw_error with
    /// fixed text. Before the fix it answered XX000 internal_error, a class Npgsql treats as
    /// connection-fatal (<c>PostgresErrorCodes.IsCriticalFailure</c>: 53, 57P01-03, 58, F0,
    /// XX), so the driver closed a session the server kept open; the ReloadChaos storm lost
    /// every pgwire session that way.
    /// </summary>
    public sealed class PgDatabaseErrorTests : IAsyncLifetime
    {
        /// <summary>SQLSTATE prefixes Npgsql 10 breaks the connection on (decompiled CriticalFailureCodes).</summary>
        private static readonly string[] NpgsqlConnectionFatalPrefixes = { "53", "57P01", "57P02", "57P03", "58", "F0", "XX" };

        private StaleReadHost _host = null!;

        public async ValueTask InitializeAsync()
            => _host = await StaleReadHost.StartAsync(nameof(PgDatabaseErrorTests), Array.Empty<string>(), new[]
            {
                "CREATE TABLE heroes (id INTEGER PRIMARY KEY, name TEXT NOT NULL, mood TEXT)",
                "INSERT INTO heroes (id, name, mood) VALUES (1, 'ash', 'calm'), (2, 'brim', 'calm')",
            });

        public async ValueTask DisposeAsync() => await _host.DisposeAsync();

        private static ClaimsPrincipal Caller() =>
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u1") }, authenticationType: "pg"));

        private Task<SimpleQueryResult> Query(string sql)
            => PgWireLoopback.RunAsync(_host.Reads, Caller(), sql, StaleReadHost.EndpointPath, TimeSpan.FromSeconds(20));

        [Fact]
        public async Task A_statement_the_database_refuses_answers_a_statement_error_not_a_connection_fatal_one()
        {
            // Control: the column is served while the database has it.
            var before = await Query("SELECT id, mood FROM heroes");
            before.HasError.Should().BeFalse(before.ErrorMessage);
            before.Rows.Select(r => r[1]).Should().Equal("calm", "calm");

            await _host.ExecuteSqlAsync("ALTER TABLE heroes DROP COLUMN mood");
            var refused = await Query("SELECT id, mood FROM heroes");

            refused.ErrorSqlState.Should().Be("HV000", "the database refused the statement: fdw_error");
            NpgsqlConnectionFatalPrefixes.Where(p => refused.ErrorSqlState!.StartsWith(p, StringComparison.Ordinal))
                .Should().BeEmpty("a statement error must not tell the driver the connection is dead");
            refused.ErrorMessage.Should().Be("the database could not run the statement.");
            refused.ErrorMessage.Should().NotContain("mood", "driver text never crosses the wire");
            refused.Rows.Should().BeEmpty();

            var other = await Query("SELECT id, name FROM heroes");
            other.HasError.Should().BeFalse(other.ErrorMessage);
            other.Rows.Select(r => r[1]).Should().Equal("ash", "brim");
        }
    }
}
