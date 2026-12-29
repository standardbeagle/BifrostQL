using System.Security.Claims;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A long-lived RESP session picks up a reloaded schema on its next command: the same
    /// authenticated connection reads a row before a migration and again after the reload, and
    /// the second read carries the added column and drops the removed one. No reconnect.
    /// </summary>
    public sealed class RespSchemaReloadTests : IAsyncLifetime
    {
        private RespRealDbHarness _harness = null!;

        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS gadgets",
            "CREATE TABLE gadgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL, legacy TEXT NULL)",
            "INSERT INTO gadgets(id, name, legacy) VALUES (1, 'widget', 'old')",
        };

        public async ValueTask InitializeAsync()
            => _harness = await RespRealDbHarness.StartAsync(nameof(RespSchemaReloadTests), Array.Empty<string>(), SeedSql);

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static ClaimsPrincipal Caller() =>
            new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user-1") }, authenticationType: "resp"));

        [Fact]
        public async Task An_open_session_reads_the_reloaded_schema_on_its_next_command()
        {
            var reloader = _harness.Services.GetRequiredService<IBifrostSchemaReloader>();

            var (before, after) = await _harness.RunAsync(Caller(), async client =>
            {
                var first = await RespWire.HGetAllAsync(client, "gadgets:1");

                await _harness.ExecAsync("ALTER TABLE gadgets ADD COLUMN colour TEXT NULL");
                await _harness.ExecAsync("UPDATE gadgets SET colour = 'blue'");
                await _harness.ExecAsync("ALTER TABLE gadgets DROP COLUMN legacy");
                (await reloader.ReloadAsync()).Succeeded.Should().BeTrue();

                // Same connection, no re-AUTH.
                var second = await RespWire.HGetAllAsync(client, "gadgets:1");
                return (first, second);
            });

            before.Should().ContainKey("legacy").And.NotContainKey("colour");
            after.Should().Contain("colour", "blue").And.NotContainKey("legacy");
            after.Should().Contain("name", "widget");
        }
    }
}
