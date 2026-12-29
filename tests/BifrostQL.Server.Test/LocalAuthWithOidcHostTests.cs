using System.Net;
using System.Net.Http.Json;
using BifrostQL.Core.Model;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// Local login next to an OIDC provider: <c>AddBifrostQL</c> with <c>JwtSettings</c> (auth
    /// enabled) registers the OIDC login and its cookie, and <c>AddBifrostLocalAuth</c> signs in to
    /// the same <c>Cookies</c> scheme. Both used to add the scheme, so the host failed with
    /// "Scheme already exists: Cookies" and local auth was usable only under <c>DisableAuth</c>.
    /// </summary>
    public sealed class LocalAuthWithOidcHostTests : IAsyncLifetime
    {
        private const string Alice = "alice@club.test";
        private const string Password = "correct horse battery";
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bifrost-localauth-oidc-{Guid.NewGuid():N}.db");
        private string ConnectionString => $"Data Source={_dbPath}";
        private WebApplication? _app;

        private static readonly PasswordHasher<string> CheapHasher = new(
            Microsoft.Extensions.Options.Options.Create(new PasswordHasherOptions { IterationCount = 1_000 }));

        public ValueTask InitializeAsync()
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            using var conn = new SqliteConnection(ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "CREATE TABLE app_users (id TEXT PRIMARY KEY, email TEXT, password_hash TEXT, " +
                "display_name TEXT, tenant_id TEXT, roles TEXT);" +
                "INSERT INTO app_users VALUES ('user-1', @alice, @hash, 'Alice', 'club-7', 'editor');";
            cmd.Parameters.AddWithValue("@alice", Alice);
            cmd.Parameters.AddWithValue("@hash", CheapHasher.HashPassword(Alice, Password));
            cmd.ExecuteNonQuery();
            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
                await _app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath))
                File.Delete(_dbPath);
        }

        private async Task<HttpClient> StartAsync(bool localAuthFirst)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Environment.EnvironmentName = Environments.Production;
            builder.WebHost.UseTestServer();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "false",
                ["Bifrost:Path"] = "/graphql",
                ["JwtSettings:Authority"] = "https://idp.example.invalid",
                ["JwtSettings:ClientId"] = "local-auth-oidc-tests",
            }).Build();

            void AddLocalAuth()
            {
                builder.Services.AddBifrostLocalAuth(ConnectionString, o => o.RequireMfa = false);
                builder.Services.AddSingleton(sp => new LocalUserStore(
                    sp.GetRequiredService<IDbConnFactory>(), sp.GetRequiredService<LocalAuthOptions>(), CheapHasher));
            }

            if (localAuthFirst)
                AddLocalAuth();
            builder.Services.AddBifrostQL(o => o
                .BindConfiguration(config.GetSection("Bifrost"))
                .AddOidc()
                .BindJwtSettings(config.GetSection("JwtSettings"))
                .BindConnectionString(ConnectionString)
                .BindProvider("sqlite"));
            if (!localAuthFirst)
                AddLocalAuth();

            _app = builder.Build();
            _app.UseAuthentication();
            _app.UseBifrostLocalAuth();
            await _app.StartAsync();
            return _app.GetTestClient();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task LocalLogin_WorksBesideTheOidcLogin_InEitherRegistrationOrder(bool localAuthFirst)
        {
            var client = await StartAsync(localAuthFirst);

            var schemes = (await _app!.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync())
                .Select(s => s.Name).ToList();
            schemes.Should().Contain(new[] { "Cookies", "oauth2" });
            schemes.Count(s => s == "Cookies").Should().Be(1);

            var login = await client.PostAsJsonAsync("/auth/login", new { login = Alice, password = Password });
            login.StatusCode.Should().Be(HttpStatusCode.NoContent);
            var cookie = login.Headers.GetValues("Set-Cookie")
                .Single(c => c.StartsWith(".AspNetCore.Cookies=", StringComparison.Ordinal)).Split(';')[0];

            using var session = new HttpRequestMessage(HttpMethod.Get, "/auth/session");
            session.Headers.Add("Cookie", cookie);
            var response = await client.SendAsync(session);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "the local session is read back through the shared cookie scheme");
            (await response.Content.ReadAsStringAsync()).Should().Contain("user-1");
        }
    }
}
