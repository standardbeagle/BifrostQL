using System.Text;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Ldap;
using BifrostQL.Server.Test.SchemaReload;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Ldap
{
    /// <summary>
    /// An LDAP search that a schema reload overtook (its entries were read against the model the
    /// endpoint served when the search started, and a reload swapped models before the read ran)
    /// answers <c>busy</c> (51) with the fixed reload text, RFC 4511's transient retry-later code,
    /// and the same search sent again is served. Before the fix the untagged refusal fell to
    /// <c>operationsError</c> (1), the generic server-fault answer, and was logged at Error.
    /// </summary>
    public sealed class LdapStraddledReloadTests : IAsyncLifetime
    {
        private StaleReadHost _host = null!;
        private LdapSearchExecutor _search = null!;

        public async ValueTask InitializeAsync()
        {
            _host = await StaleReadHost.StartAsync(nameof(LdapStraddledReloadTests), new[]
            {
                ":root { ldap-base-dn: dc=example,dc=com }",
                "main.users { ldap-object-class: inetOrgPerson; ldap-dn-template: uid={username},ou=people; ldap-attributes: uid=username,cn=full_name }",
            }, new[]
            {
                "CREATE TABLE users (id INTEGER PRIMARY KEY, username TEXT NOT NULL, full_name TEXT NOT NULL)",
                "INSERT INTO users (id, username, full_name) VALUES (1, 'alice', 'Alice Smith'), (2, 'bob', 'Bob Jones')",
            });
            _search = new LdapSearchExecutor(
                _host.Reads,
                new LdapWireOptions { PagedResultsCookieSecret = "straddle-test-cookie-secret", Endpoint = StaleReadHost.EndpointPath });
        }

        public async ValueTask DisposeAsync() => await _host.DisposeAsync();

        private Task<LdapSearchOutcome> SearchAsync()
        {
            var session = new LdapSessionState
            {
                TlsEstablished = true,
                Authenticated = true,
                IsAnonymous = false,
                UserContext = new Dictionary<string, object?> { ["sub"] = "reader" },
            };
            var request = new LdapSearchRequest(
                "dc=example,dc=com", LdapSearchScope.WholeSubtree, 0, 0, 0, false,
                new LdapFilter.Comparison(LdapProtocol.FilterEqualityMatch, "uid", Encoding.UTF8.GetBytes("alice")),
                Array.Empty<string>());
            return _search.ExecuteAsync(request, Array.Empty<LdapControl>(), session, CancellationToken.None);
        }

        [Fact]
        public async Task A_search_a_reload_overtook_answers_busy_with_the_reload_text_and_the_retry_is_served()
        {
            _host.Reads.Arm();
            var stale = await SearchAsync();

            _host.Reads.Reloads.Should().Be(1, "the reload really landed between the model fetch and the read");
            stale.ResultCode.Should().Be(LdapResultCode.Busy, "a retryable code, not operationsError");
            stale.Diagnostic.Should().Be(QueryIntentExecutor.StaleModelMessage);
            stale.Entries.Should().BeEmpty();

            var retry = await SearchAsync();
            retry.ResultCode.Should().Be(LdapResultCode.Success, retry.Diagnostic);
            retry.Entries.Select(e => e.ObjectName).Should().Equal("uid=alice,ou=people,dc=example,dc=com");
        }
    }
}
