using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Server.Grpc;
using BifrostQL.Sqlite;
using BifrostQL.Tests.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// A host that serves GraphQL and gRPC together. <c>UseBifrostQL()</c>'s login gate covers every
    /// route, so it refused a gRPC call with no valid credential in HTTP (a bare 401 or 403, or a
    /// redirect to the browser login) before the gRPC front door could answer. The refusal has to
    /// stay where it is and be a gRPC status. Real sockets: the gate tells the listeners apart by the
    /// port that accepted the request.
    /// </summary>
    public sealed class GrpcHostLoginGateTests : IAsyncLifetime
    {
        private const string List = "/bifrostql.BifrostQuery/Listnotes";
        private const string UnknownMethod = "/bifrostql.BifrostQuery/Listnothing";
        private const string Reflection = "/grpc.reflection.v1alpha.ServerReflection/ServerReflectionInfo";
        private const string Audience = "bifrost-api";
        private const string ApiIssuer = "https://api-issuer.test";
        private const string SigningKey = "grpc-login-gate-tests-key-0123456789abcdef";
        private const string FixedMessage = "The request could not be authenticated.";

        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bifrost-grpc-gate-{Guid.NewGuid():N}.db");

        public async ValueTask InitializeAsync()
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            await using var conn = new SqliteConnection($"Data Source={_dbPath}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL); INSERT INTO notes(body) VALUES ('n1');";
            await cmd.ExecuteNonQueryAsync();
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
            return ValueTask.CompletedTask;
        }

        public static TheoryData<bool, string, string> RefusedCalls()
        {
            var data = new TheoryData<bool, string, string>();
            foreach (var oidcLogin in new[] { false, true })
                foreach (var path in new[] { List, UnknownMethod, Reflection })
                    foreach (var credential in new[] { "none", "not-a-token", "wrong-signature", "wrong-audience", "oversized" })
                        data.Add(oidcLogin, path, credential);
            return data;
        }

        [Theory]
        [MemberData(nameof(RefusedCalls))]
        public async Task A_grpc_call_without_a_valid_credential_is_refused_with_a_grpc_status(
            bool oidcLogin, string path, string credential)
        {
            await using var host = await StartAsync(oidcLogin);

            var response = await PostGrpcAsync(host.GrpcPort, path, Credential(credential));

            ShouldBeUnauthenticated(response);
            // The gate itself refuses: nothing behind it ever saw the call.
            host.Passed.Should().BeEmpty("an anonymous call must not get past the login gate");
        }

        [Fact]
        public async Task A_token_from_an_issuer_this_host_does_not_map_is_refused_with_the_same_grpc_status()
        {
            // The signature is valid, so the caller authenticates; the gate refuses the unmapped issuer.
            await using var host = await StartAsync(oidcLogin: true);

            ShouldBeUnauthenticated(await PostGrpcAsync(host.GrpcPort, List, Token()));
            host.Passed.Should().BeEmpty();
        }

        [Fact]
        public async Task A_valid_token_is_served()
        {
            await using var host = await StartAsync(oidcLogin: false);

            var response = await PostGrpcAsync(host.GrpcPort, List, Token());

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            Trailer(response, "grpc-status").Should().Be("0");
            Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()).Should().Contain("n1");
        }

        [Fact]
        public async Task No_other_route_answers_on_the_grpc_port_and_the_host_port_keeps_its_answers()
        {
            await using var host = await StartAsync(oidcLogin: false);

            // The gRPC port serves the gRPC services and nothing else, with or without a token.
            foreach (var path in new[] { "/graphql", "/graphiql", "/host-route" })
                foreach (var token in new[] { null, Token() })
                    (await PostGrpcAsync(host.GrpcPort, path, token)).StatusCode.Should().Be(
                        HttpStatusCode.NotFound, "{0} is not a gRPC route", path);

            // On the host's own port the login gate answers as before: 401, in HTTP.
            foreach (var path in new[] { "/graphql", "/host-route", List })
            {
                var refused = await PostJsonAsync(host.HttpPort, path, token: null);
                refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "{0} needs a sign-in", path);
                refused.Headers.Contains("grpc-status").Should().BeFalse();
                (await refused.Content.ReadAsStringAsync()).Should().BeEmpty();
            }
            host.Passed.Should().BeEmpty();

            // Control: the same routes with a token.
            var graphQl = await PostJsonAsync(host.HttpPort, "/graphql", Token());
            graphQl.StatusCode.Should().Be(HttpStatusCode.OK);
            (await graphQl.Content.ReadAsStringAsync()).Should().Contain("n1");
            (await PostJsonAsync(host.HttpPort, "/host-route", Token())).StatusCode.Should().Be(HttpStatusCode.OK);
            (await PostJsonAsync(host.HttpPort, List, Token())).StatusCode.Should().Be(HttpStatusCode.NotFound,
                "the gRPC methods answer only on the gRPC port");
        }

        // ---- fixture ---------------------------------------------------------

        private static void ShouldBeUnauthenticated(HttpResponseMessage response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK, "a gRPC refusal travels in grpc-status, not in the HTTP status");
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/grpc");
            Trailer(response, "grpc-status").Should().Be("16", "16 is UNAUTHENTICATED");
            Uri.UnescapeDataString(Trailer(response, "grpc-message")!).Should().Be(FixedMessage);
        }

        /// <summary>A gRPC status value: in the header block of a trailers-only answer, else in the trailers.</summary>
        private static string? Trailer(HttpResponseMessage response, string name)
            => response.Headers.TryGetValues(name, out var header) ? header.Single()
                : response.TrailingHeaders.TryGetValues(name, out var trailer) ? trailer.Single() : null;

        private static string? Credential(string kind) => kind switch
        {
            "none" => null,
            "not-a-token" => "not-a-token",
            "wrong-signature" => Token(key: "a-different-key-that-is-long-enough-0123456789"),
            "wrong-audience" => Token(audience: "another-api"),
            _ => new string('x', 12_000),
        };

        private static string Token(string audience = Audience, string key = SigningKey)
            => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = ApiIssuer,
                Audience = audience,
                Claims = new Dictionary<string, object> { ["sub"] = "api-sub-1" },
                Expires = DateTime.UtcNow.AddMinutes(5),
                SigningCredentials = new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256),
            });

        private sealed record GateHost(WebApplication App, int GrpcPort, int HttpPort, ConcurrentQueue<string> Passed) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => App.DisposeAsync();
        }

        private Task<GateHost> StartAsync(bool oidcLogin)
            => LoopbackPort.StartWithRetryAsync(() => StartOnceAsync(oidcLogin, LoopbackPort.Probe()));

        private async Task<GateHost> StartOnceAsync(bool oidcLogin, int grpcPort)
        {
            var values = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "false",
                ["Bifrost:Path"] = "/graphql",
                ["Bifrost:Playground"] = "/graphiql",
                ["JwtSettings:Bearer:Issuer"] = ApiIssuer,
                ["JwtSettings:Bearer:Audience"] = Audience,
                ["JwtSettings:Bearer:SigningKey"] = SigningKey,
            };
            if (oidcLogin)
            {
                values["JwtSettings:Authority"] = OidcTestProvider.Issuer;
                values["JwtSettings:ClientId"] = OidcTestProvider.ClientId;
                values["JwtSettings:ClientSecret"] = "client-secret";
                values["JwtSettings:Mapper"] = "google";
            }
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            var builder = WebApplication.CreateBuilder();
            builder.Environment.EnvironmentName = Environments.Production;
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
            builder.WebHost.UseUrls();
            builder.Services.AddBifrostQL(o => o
                .BindConfiguration(config.GetSection("Bifrost"))
                .BindJwtSettings(config.GetSection("JwtSettings"))
                .BindConnectionString($"Data Source={_dbPath}")
                .BindProvider("sqlite"));
            if (oidcLogin)
                new OidcTestProvider().Attach(builder.Services);
            builder.Services.AddBifrostGrpc(o => o.Port = grpcPort);

            var passed = new ConcurrentQueue<string>();
            var app = builder.Build();
            try
            {
                app.UseBifrostQL();
                // Everything a host mounts after UseBifrostQL() relies on the gate: record any
                // unauthenticated request that reaches this point.
                app.Use(async (http, next) =>
                {
                    if (http.User.Identity?.IsAuthenticated != true)
                        passed.Enqueue(http.Request.Path);
                    await next(http);
                });
                app.Map("/host-route", branch => branch.Run(http => http.Response.WriteAsync("host-route-served")));
                await app.MapBifrostGrpcAsync();
                await app.StartAsync();
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
            var httpPort = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
                .Select(a => BindingAddress.Parse(a).Port).Single(p => p != grpcPort);
            return new GateHost(app, grpcPort, httpPort, passed);
        }

        private static async Task<HttpResponseMessage> PostGrpcAsync(int port, string path, string? token)
        {
            using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
            // An empty, uncompressed gRPC frame: [compressed=0][length=0].
            var content = new ByteArrayContent(new byte[5]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{path}")
            {
                Content = content,
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.TryAddWithoutValidation("te", "trailers");
            if (token is not null)
                request.Headers.TryAddWithoutValidation("authorization", $"Bearer {token}");
            var response = await client.SendAsync(request);
            await response.Content.LoadIntoBufferAsync();
            return response;
        }

        private static async Task<HttpResponseMessage> PostJsonAsync(int port, string path, string? token)
        {
            using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{path}")
            {
                Content = JsonContent.Create(new { query = "{ notes { data { body } } }" }),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(request);
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
    }
}
