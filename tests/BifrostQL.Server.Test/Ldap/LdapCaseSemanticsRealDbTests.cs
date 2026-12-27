using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Ldap;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test.Ldap
{
    /// <summary>
    /// The in-memory evaluator is the documented truth for which entries a search returns: text
    /// attributes compare with caseIgnoreMatch (RFC 4517), and approxMatch is equality. The SQL
    /// pushdown only narrows what is fetched, so it must never exclude an entry the evaluator would
    /// return. It pushed text equality and ordering as plain <c>=</c> / <c>&gt;=</c>, which SQLite
    /// and PostgreSQL compare case-sensitively, so <c>(uid=ALICE)</c> found nothing; and it compiled
    /// <c>(objectClass~=…)</c> to match nothing, though the evaluator accepts it. The shared test fake
    /// compares case-insensitively and hid both, so this drives a real SQLite pipeline.
    /// </summary>
    public sealed class LdapCaseSemanticsRealDbTests : IAsyncLifetime
    {
        private const string EndpointPath = "/graphql";
        private readonly string _connString = $"Data Source=ldapcase_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        private SqliteConnection _keepAlive = null!;
        private IHost _host = null!;
        private LdapSearchExecutor _executor = null!;

        public async ValueTask InitializeAsync()
        {
            _keepAlive = new SqliteConnection(_connString);
            await _keepAlive.OpenAsync();
            foreach (var sql in new[]
            {
                "CREATE TABLE users (id INTEGER PRIMARY KEY, username TEXT NOT NULL, full_name TEXT NOT NULL, password_hash TEXT NOT NULL)",
                "INSERT INTO users(id, username, full_name, password_hash) VALUES (1,'alice','Alice Smith','x'),(2,'bob','Bob Jones','x'),(3,'zed','Zed Ward','x')",
            })
            {
                await using var cmd = new SqliteCommand(sql, _keepAlive);
                await cmd.ExecuteNonQueryAsync();
            }

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var builder = new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = _connString;
                    e.Provider = "sqlite";
                    e.Path = EndpointPath;
                    e.Metadata = new[]
                    {
                        ":root { ldap-base-dn: dc=example,dc=com }",
                        "main.users { ldap-object-class: inetOrgPerson; ldap-dn-template: uid={username},ou=people; ldap-attributes: uid=username,cn=full_name; ldap-credential: password_hash }",
                    };
                    e.DisableAuth = true;
                })));
                web.Configure(_ => { });
            });
            _host = await builder.StartAsync();
            _executor = new LdapSearchExecutor(
                _host.Services.GetRequiredService<IQueryIntentExecutor>(),
                new LdapWireOptions { PagedResultsCookieSecret = "case-test-cookie-secret", Endpoint = EndpointPath });
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
        }

        private async Task<IReadOnlyList<string>> SearchAsync(LdapFilter filter)
        {
            var session = new LdapSessionState
            {
                TlsEstablished = true,
                Authenticated = true,
                IsAnonymous = false,
                UserContext = new Dictionary<string, object?> { ["sub"] = "reader" },
            };
            var request = new LdapSearchRequest(
                "dc=example,dc=com", LdapSearchScope.WholeSubtree, 0, 0, 0, false, filter, Array.Empty<string>());
            var outcome = await _executor.ExecuteAsync(request, Array.Empty<LdapControl>(), session, CancellationToken.None);
            outcome.ResultCode.Should().Be(LdapResultCode.Success, outcome.Diagnostic);
            return outcome.Entries.Select(e => e.ObjectName).OrderBy(n => n, StringComparer.Ordinal).ToList();
        }

        private static LdapFilter Cmp(byte tag, string attribute, string value) =>
            new LdapFilter.Comparison(tag, attribute, Encoding.UTF8.GetBytes(value));

        private static string Dn(string uid) => $"uid={uid},ou=people,dc=example,dc=com";

        [Fact]
        public async Task Control_exact_case_equality_is_served()
            => (await SearchAsync(Cmp(LdapProtocol.FilterEqualityMatch, "uid", "alice"))).Should().Equal(Dn("alice"));

        [Fact]
        public async Task Text_equality_ignores_case_as_the_evaluator_does()
            => (await SearchAsync(Cmp(LdapProtocol.FilterEqualityMatch, "uid", "ALICE"))).Should().Equal(Dn("alice"));

        [Fact]
        public async Task Approx_match_on_text_is_equality_ignoring_case()
            => (await SearchAsync(Cmp(LdapProtocol.FilterApproxMatch, "uid", "Alice"))).Should().Equal(Dn("alice"));

        [Fact]
        public async Task Text_ordering_ignores_case_as_the_evaluator_does()
        {
            // caseIgnore ordering: "BOB JONES" and "ZED WARD" are >= "BOB JONES", "ALICE SMITH" is not.
            // A case-sensitive SQL '>=' put 'Bob…' and 'Zed…' below 'bob jones' and fetched neither.
            (await SearchAsync(Cmp(LdapProtocol.FilterGreaterOrEqual, "cn", "bob jones")))
                .Should().Equal(Dn("bob"), Dn("zed"));
            (await SearchAsync(Cmp(LdapProtocol.FilterLessOrEqual, "cn", "BOB JONES")))
                .Should().Equal(Dn("alice"), Dn("bob"));
        }

        [Fact]
        public async Task Approx_match_on_objectClass_is_equality()
        {
            (await SearchAsync(Cmp(LdapProtocol.FilterApproxMatch, "objectClass", "inetorgperson")))
                .Should().Equal(Dn("alice"), Dn("bob"), Dn("zed"));
            (await SearchAsync(new LdapFilter.Not(Cmp(LdapProtocol.FilterApproxMatch, "objectClass", "inetOrgPerson"))))
                .Should().BeEmpty();
        }
    }
}
