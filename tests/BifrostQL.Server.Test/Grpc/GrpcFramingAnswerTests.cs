using System.Net;
using System.Net.Http.Headers;
using BifrostQL.Core.Model;
using BifrostQL.Server.Grpc;
using BifrostQL.Sqlite;
using BifrostQL.Tests.Shared;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// A method the caller may not use and a method that does not exist give one answer, byte for
    /// byte, whatever message comes with the call: the caller and the method are checked before the
    /// message is read. Real sockets and raw frames, because a gRPC client cannot send a bad one.
    /// </summary>
    public sealed class GrpcFramingAnswerTests : IAsyncLifetime
    {
        private const string Service = "/bifrostql.BifrostQuery/";
        private const string Member = "u1||member|";
        private const string Unimplemented = "12";
        private const string Unauthenticated = "16";

        private static readonly string[] Verbs = { "Get", "List", "Stream", "Insert", "Update", "Delete" };

        private static readonly Dictionary<string, Call> Calls = new()
        {
            ["empty message"] = new(new byte[5]),
            ["no frame"] = new(Array.Empty<byte>()),
            ["truncated header"] = new(new byte[] { 0, 0 }),
            ["truncated message"] = new(new byte[] { 0, 0, 0, 0, 10, 1, 2 }),
            ["declared over the size limit"] = new(new byte[] { 0, 0, 0x60, 0, 0, 1 }),
            ["two messages"] = new(new byte[10]),
            ["not protobuf"] = new(new byte[] { 0, 0, 0, 0, 2, 0xFF, 0xFF }),
            ["compressed without an encoding"] = new(new byte[] { 1, 0, 0, 0, 0 }),
            ["unknown encoding"] = new(new byte[] { 1, 0, 0, 0, 0 }, Encoding: "nope"),
            ["damaged gzip"] = new(new byte[] { 1, 0, 0, 0, 2, 1, 2 }, Encoding: "gzip"),
            ["gRPC-Web"] = new(new byte[5], ContentType: "application/grpc-web"),
            ["JSON"] = new(new byte[5], ContentType: "application/json"),
            ["no content type"] = new(new byte[5], ContentType: null),
            ["GET"] = new(null, Method: "GET", ContentType: null),
            ["PUT"] = new(new byte[5], Method: "PUT"),
            ["preflight"] = new(null, Method: "OPTIONS", ContentType: null),
        };

        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"bifrost-grpc-framing-{Guid.NewGuid():N}.db");
        private WebApplication _app = null!;
        private HttpClient _client = null!;

        private sealed record Call(
            byte[]? Body, string? Encoding = null, string? ContentType = "application/grpc", string Method = "POST");

        private sealed record Answer(string? GrpcStatus, string Wire);

        public async ValueTask InitializeAsync()
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT);" +
                                  "CREATE TABLE plans (id INTEGER PRIMARY KEY, body TEXT);" +
                                  "CREATE TABLE rates (id INTEGER PRIMARY KEY, body TEXT);";
                await cmd.ExecuteNonQueryAsync();
            }

            (_app, var port) = await LoopbackPort.StartWithRetryAsync(async () =>
            {
                var grpcPort = LoopbackPort.Probe();
                return (await StartAsync(grpcPort), grpcPort);
            });
            _client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}"),
                Timeout = TimeSpan.FromSeconds(30),
            };
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            File.Delete(_dbPath);
        }

        private async Task<WebApplication> StartAsync(int grpcPort)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel();
            builder.WebHost.UseUrls();
            builder.Services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
            {
                e.ConnectionString = $"Data Source={_dbPath}";
                e.Provider = "sqlite";
                e.Path = "/graphql";
                e.DisableAuth = true;
                e.Metadata = new[]
                {
                    "*.notes { grpc-write: enabled }",
                    "*.rates { grpc-write: enabled; policy-actions: read, create[boss], update[boss], delete[boss] }",
                    "*.plans { grpc-write: enabled; policy-actions: read[boss], create[boss], update[boss], delete[boss] }",
                };
            }));
            builder.Services.AddSingleton<IBifrostAuthContextFactory, HeaderTestAuthContextFactory>();
            builder.Services.AddBifrostGrpc(o =>
            {
                o.Endpoint = "/graphql";
                o.Port = grpcPort;
                o.EnableWrites = true;
            });
            var app = builder.Build();
            try
            {
                app.UseRouting();
                await app.MapBifrostGrpcAsync();
                app.MapFallback(() => "the host's page");
                await app.StartAsync();
                return app;
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        public static TheoryData<string, string> EveryCall() => CallsOf(Verbs);

        public static TheoryData<string, string> EveryWrite() => CallsOf(Verbs[3..]);

        private static TheoryData<string, string> CallsOf(string[] verbs)
        {
            var data = new TheoryData<string, string>();
            foreach (var verb in verbs)
                foreach (var call in Calls.Keys)
                    data.Add(verb, call);
            return data;
        }

        [Theory]
        [MemberData(nameof(EveryCall))]
        public async Task An_unavailable_method_answers_any_message_like_a_method_that_does_not_exist(string verb, string call)
        {
            foreach (var identity in new[] { Member, null })
            {
                var unavailable = await SendAsync($"{verb}plans", Calls[call], identity);
                var missing = await SendAsync($"{verb}nothing", Calls[call], identity);

                unavailable.Should().Be(missing, "caller: {0}", identity ?? "none");
                if (Calls[call].Method == "POST" && Calls[call].ContentType?.StartsWith("application/grpc", StringComparison.Ordinal) == true)
                    unavailable.GrpcStatus.Should().Be(identity is null ? Unauthenticated : Unimplemented);
            }
        }

        [Theory]
        [MemberData(nameof(EveryWrite))]
        public async Task A_write_the_caller_may_not_do_answers_any_message_like_a_method_that_does_not_exist(string verb, string call)
        {
            (await SendAsync($"{verb}rates", Calls[call], Member)).Should().Be(await SendAsync($"{verb}nothing", Calls[call], Member));
        }

        [Fact]
        public async Task A_caller_who_may_use_the_method_is_told_what_is_wrong_with_the_message()
        {
            foreach (var verb in Verbs)
            {
                (await SendAsync($"{verb}notes", Calls["truncated message"], Member)).GrpcStatus.Should().Be("13", verb);
                (await SendAsync($"{verb}notes", Calls["declared over the size limit"], Member)).GrpcStatus.Should().Be("8", verb);
                (await SendAsync($"{verb}notes", Calls["not protobuf"], Member)).GrpcStatus.Should().Be("3", verb);
                foreach (var call in new[] { "JSON", "no content type", "GET" })
                {
                    var answer = await SendAsync($"{verb}notes", Calls[call], Member);
                    answer.Wire.Should().StartWith("415", "{0}, {1}", verb, call);
                    answer.GrpcStatus.Should().Be("13", "{0}, {1}", verb, call);
                }
            }
            (await SendAsync("Listnotes", Calls["empty message"], Member)).GrpcStatus.Should().Be("0");
            // The role that may use the other table is served it.
            (await SendAsync("Listplans", Calls["empty message"], "u2||boss|")).GrpcStatus.Should().Be("0");
        }

        private async Task<Answer> SendAsync(string method, Call call, string? identity)
        {
            using var request = new HttpRequestMessage(new HttpMethod(call.Method), Service + method)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            if (call.Body is not null)
            {
                request.Content = new ByteArrayContent(call.Body);
                if (call.ContentType is not null)
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue(call.ContentType);
            }
            request.Headers.TryAddWithoutValidation("te", "trailers");
            if (call.Method == "OPTIONS")
            {
                request.Headers.TryAddWithoutValidation("Origin", "https://app.example");
                request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            }
            if (call.Encoding is not null)
                request.Headers.TryAddWithoutValidation("grpc-encoding", call.Encoding);
            if (identity is not null)
                request.Headers.TryAddWithoutValidation(GrpcRealDbHarness.IdentityHeader, identity);

            using var response = await _client.SendAsync(request);
            var body = Convert.ToHexString(await response.Content.ReadAsByteArrayAsync());
            static IEnumerable<string> Lines(string part, HttpHeaders headers)
                => headers.NonValidated.Where(h => h.Key != "Date").Select(h => $"{part} {h.Key}: {h.Value}").Order(StringComparer.Ordinal);
            var wire = string.Join('\n', new[] { ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture) }
                .Concat(Lines("header", response.Headers))
                .Concat(Lines("header", response.Content.Headers))
                .Concat(Lines("trailer", response.TrailingHeaders))
                .Append(body));
            var status = response.Headers.TryGetValues("grpc-status", out var head) ? head.Single()
                : response.TrailingHeaders.TryGetValues("grpc-status", out var trailer) ? trailer.Single() : null;
            return new Answer(status, wire);
        }
    }
}
