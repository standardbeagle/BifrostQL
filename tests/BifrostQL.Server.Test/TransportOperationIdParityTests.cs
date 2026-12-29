using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// #89: every wire that runs GraphQL carries the caller's operation id to the same server slot,
/// so a retried write replays instead of running twice, and the <c>OPERATION_ID_*</c> refusals
/// read the same on each. Three wires on one host, one database, one store: the GraphQL HTTP
/// mount (<c>Idempotency-Key</c> header), the binary WebSocket (<see cref="BifrostMessage.OperationId"/>,
/// field 15) and the protocol-frontend mount <c>UseBifrostGraphQL</c> (the header again).
/// </summary>
public sealed class TransportOperationIdParityTests : IAsyncLifetime
{
    private const string GraphQlPath = "/graphql";
    private const string FrontendPath = "/gql-frontend";
    private const string SocketPath = "/bifrost-ws";
    private const string UserHeader = "X-Test-User";
    private const string User = "user-a";

    private string _dbPath = null!;
    private IHost _host = null!;
    private uint _requestId;

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"transport-operation-id-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL);" +
            "INSERT INTO notes(id, title) VALUES (1, 'seed');" +
            "CREATE TABLE ledger (id INTEGER PRIMARY KEY, name TEXT NOT NULL);" +
            "INSERT INTO ledger(id, name) VALUES (1, 'seed');" +
            "CREATE TABLE operation_ids (tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL, " +
            "table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL, input_hash TEXT NOT NULL, " +
            "result TEXT NULL, created_at TEXT NOT NULL, PRIMARY KEY (tenant, caller, operation_id, field_name));");

        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = $"Data Source={_dbPath}";
                    e.Provider = "sqlite";
                    e.Path = GraphQlPath;
                    e.DisableAuth = true;
                    e.Metadata = new[]
                    {
                        ":root { operation-id-store: main.operation_ids }",
                        "main.operation_ids { visibility: hidden }",
                        "main.notes { operation-id: optional }",
                        "main.ledger { operation-id: required }",
                    };
                }));
                services.AddBifrostEngine();
            });
            web.Configure(app =>
            {
                // Stands in for the host's authentication: a principal on every request, the
                // WebSocket upgrade included.
                app.Use((context, next) =>
                {
                    if (context.Request.Headers.TryGetValue(UserHeader, out var user))
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(
                            new[] { new Claim(ClaimTypes.NameIdentifier, user.ToString()) }, "test"));
                    return next(context);
                });
                app.UseBifrostEndpoints();
                app.UseBifrostGraphQL(FrontendPath);
                app.UseWebSockets();
                app.UseBifrostBinary(SocketPath, graphqlPath: GraphQlPath);
            });
        }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    // ---- replay -------------------------------------------------------------

    /// <summary>
    /// The issue's case: a write sent over the binary wire, its socket dropped, and the write sent
    /// again on a new socket with the same operation id. One row, and the retry answers with the
    /// recorded result (the first insert's key).
    /// </summary>
    [Fact]
    public async Task Binary_retry_with_the_same_operation_id_writes_one_row_and_replays_the_recorded_result()
    {
        const string insert = """mutation { notes(insert: { title: "retried" }) }""";

        var first = await BinaryAsync(insert, User, "op-binary");
        var retry = await BinaryAsync(insert, User, "op-binary");

        first.Errors.Should().BeEmpty();
        first.Data.Should().Contain("\"notes\":", "the first write answers with its key");
        retry.Errors.Should().BeEmpty();
        retry.Data.Should().Be(first.Data, "the retry answers with the recorded result");
        (await CountAsync("SELECT count(*) FROM notes WHERE title = 'retried'")).Should().Be(1, "the retry did not write again");
        (await CountAsync("SELECT count(*) FROM operation_ids WHERE operation_id = 'op-binary'")).Should().Be(1);
    }

    /// <summary>The same retry through the protocol-frontend mount's Idempotency-Key header.</summary>
    [Fact]
    public async Task Frontend_retry_with_the_same_idempotency_key_writes_one_row_and_replays_the_recorded_result()
    {
        const string insert = """mutation { notes(insert: { title: "frontend-retried" }) }""";

        var first = await HttpAsync(FrontendPath, insert, User, "op-frontend");
        var retry = await HttpAsync(FrontendPath, insert, User, "op-frontend");

        first.Errors.Should().BeEmpty();
        retry.Data.Should().Be(first.Data, "the retry answers with the recorded result");
        (await CountAsync("SELECT count(*) FROM notes WHERE title = 'frontend-retried'")).Should().Be(1, "the retry did not write again");
    }

    /// <summary>
    /// The record is the caller's, not the wire's: a write recorded over HTTP and retried over the
    /// binary wire (the desktop UI's transport toggle flipped between the two) replays.
    /// </summary>
    [Fact]
    public async Task Write_recorded_over_http_replays_when_retried_over_binary()
    {
        const string insert = """mutation { notes(insert: { title: "crossed" }) }""";

        var http = await HttpAsync(GraphQlPath, insert, User, "op-crossed");
        var binary = await BinaryAsync(insert, User, "op-crossed");

        http.Errors.Should().BeEmpty();
        binary.Errors.Should().BeEmpty();
        binary.Data.Should().Be(http.Data);
        (await CountAsync("SELECT count(*) FROM notes WHERE title = 'crossed'")).Should().Be(1);
    }

    // ---- refusal parity -----------------------------------------------------

    public static TheoryData<string, string, bool, string?, string> Refusals => new()
    {
        // case, document, authenticated, operation id, the code HTTP answers with
        { "required", """mutation { ledger(update: { id: 1, name: "unrecorded" }) }""", true, null, "OPERATION_ID_REQUIRED" },
        { "reused", """mutation { notes(update: { id: 1, title: "second" }) }""", true, "op-reused", "OPERATION_ID_REUSED" },
        { "unsupported", """mutation { notes(sync: { id: 1, title: "synced" }) }""", true, "op-sync", "OPERATION_ID_UNSUPPORTED" },
        { "anonymous", """mutation { notes(update: { id: 1, title: "anonymous" }) }""", false, "op-anonymous", "OPERATION_ID_ANONYMOUS" },
        { "too long", """mutation { notes(update: { id: 1, title: "long" }) }""", true, new string('k', 201), "INVALID_VALUE" },
    };

    /// <summary>
    /// Each operation-id refusal, sent with the same id over the three wires: the binary wire and
    /// the frontend mount answer with HTTP's errors exactly (message, code, path), and nothing is
    /// written. The "reused" case first records the id over HTTP for a different write; the
    /// binary and frontend probes then meet that HTTP record, which is the owner-keyed store.
    /// </summary>
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Operation_id_refusal_reads_the_same_over_http_binary_and_the_frontend_mount(
        string @case, string document, bool authenticated, string? operationId, string expectedCode)
    {
        _ = @case;
        var user = authenticated ? User : null;
        if (expectedCode == "OPERATION_ID_REUSED")
            (await HttpAsync(GraphQlPath, """mutation { notes(update: { id: 1, title: "first" }) }""", User, operationId))
                .Errors.Should().BeEmpty("the id is first recorded for another write");
        var before = await StateAsync();

        var http = await HttpAsync(GraphQlPath, document, user, operationId);
        var binary = await BinaryAsync(document, user, operationId);
        var frontend = await HttpAsync(FrontendPath, document, user, operationId);

        http.Errors.Select(e => e.Code).Should().Contain(expectedCode,
            "the fixture must produce the refusal over HTTP, or the parity below is vacuous");
        binary.Errors.Should().Equal(http.Errors, "the binary wire answers as HTTP does: message, code and path");
        frontend.Errors.Should().Equal(http.Errors, "the frontend mount answers as HTTP does: message, code and path");
        (await StateAsync()).Should().Be(before, "a refused write changes nothing on any wire");
    }

    /// <summary>
    /// An empty id is a blank id on every wire, refused, never "no id" (which would run the write
    /// unrecorded on an optional table). The binary envelope keeps field 15's presence for it. The
    /// test client cannot put an empty header on the wire, so the HTTP side sends the blank id as
    /// the <c>_operationId</c> argument, which the server validates by the same rule.
    /// </summary>
    [Fact]
    public async Task Empty_operation_id_is_refused_as_blank_over_http_and_binary()
    {
        const string update = """mutation { notes(update: { id: 1, title: "blank" }) }""";

        var http = await HttpAsync(GraphQlPath,
            """mutation { notes(update: { id: 1, title: "blank" }, _operationId: "") }""", User, operationId: null);
        var binary = await BinaryAsync(update, User, "");

        http.Errors.Select(e => e.Code).Should().Contain("INVALID_VALUE");
        binary.Errors.Should().Equal(http.Errors);
        (await StateAsync()).Should().Contain("notes:seed", "a blank id never runs the write");
    }

    /// <summary>
    /// A repeated Idempotency-Key header is refused with the same 400 on both HTTP mounts that run
    /// GraphQL: the frontend mount used to drop the header and run the write unrecorded.
    /// </summary>
    [Fact]
    public async Task Repeated_idempotency_key_header_is_refused_on_both_http_mounts()
    {
        const string update = """mutation { notes(update: { id: 1, title: "repeated" }) }""";

        var answers = new List<(HttpStatusCode Status, string Body)>();
        foreach (var path in new[] { GraphQlPath, FrontendPath })
        {
            using var request = Request(path, update, User, operationId: null);
            request.Headers.TryAddWithoutValidation("Idempotency-Key", new[] { "op-one", "op-two" });
            using var response = await _host.GetTestClient().SendAsync(request);
            answers.Add((response.StatusCode, await response.Content.ReadAsStringAsync()));
        }

        answers.Should().AllSatisfy(a =>
        {
            a.Status.Should().Be(HttpStatusCode.BadRequest);
            a.Body.Should().Contain(OperationIdHeader.MultipleValuesMessage);
        });
        (await StateAsync()).Should().Contain("notes:seed");
    }

    // ---- operation name -----------------------------------------------------

    /// <summary>
    /// The HTTP body's operationName picks one operation of a multi-operation document; the
    /// binary envelope carries it as field 16. Before, the binary wire dropped it and every such
    /// document failed.
    /// </summary>
    [Fact]
    public async Task Operation_name_picks_the_same_operation_over_http_and_binary()
    {
        const string document = "query First { notes { data { title } } } query Second { ledger { data { name } } }";

        var http = await HttpAsync(GraphQlPath, document, User, operationId: null, operationName: "Second");
        var binary = await BinaryAsync(document, User, operationId: null, operationName: "Second");

        http.Errors.Should().BeEmpty();
        http.Data.Should().Contain("ledger").And.NotContain("notes", "the fixture picks the second operation");
        binary.Errors.Should().BeEmpty();
        binary.Data.Should().Be(http.Data);
    }

    // ---- wires --------------------------------------------------------------

    private sealed record Answer(IReadOnlyList<WireError> Errors, string? Data);

    private sealed record WireError(string Message, string Code, string Path);

    private HttpRequestMessage Request(string path, string document, string? user, string? operationId, string? operationName = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query = document, operationName }), Encoding.UTF8, "application/json"),
        };
        if (user is not null)
            request.Headers.Add(UserHeader, user);
        if (operationId is not null)
            request.Headers.TryAddWithoutValidation("Idempotency-Key", operationId);
        return request;
    }

    private async Task<Answer> HttpAsync(string path, string document, string? user, string? operationId, string? operationName = null)
    {
        using var request = Request(path, document, user, operationId, operationName);
        using var response = await _host.GetTestClient().SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return Parse(await response.Content.ReadAsByteArrayAsync(), envelopeCodes: null);
    }

    /// <summary>
    /// One request on a new socket, closed afterwards: each call is what a client sends after a
    /// dropped connection. Each error's code comes from the envelope (field 14) and must match the
    /// payload's own, so both carriers are checked.
    /// </summary>
    private async Task<Answer> BinaryAsync(string document, string? user, string? operationId, string? operationName = null)
    {
        var client = _host.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            if (user is not null)
                request.Headers[UserHeader] = user;
        };
        var uri = new UriBuilder(_host.GetTestServer().BaseAddress) { Scheme = "ws", Path = SocketPath }.Uri;
        using var socket = await client.ConnectAsync(uri, CancellationToken.None);

        var frame = new BifrostMessage
        {
            RequestId = ++_requestId,
            Type = document.TrimStart().StartsWith("mutation", StringComparison.Ordinal) ? BifrostMessageType.Mutation : BifrostMessageType.Query,
            Query = document,
            OperationId = operationId,
            OperationName = operationName ?? "",
        };
        await socket.SendAsync(frame.ToBytes(), WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

        var buffer = new byte[64 * 1024];
        var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
        received.EndOfMessage.Should().BeTrue();
        var response = BifrostMessage.FromBytes(buffer, 0, received.Count);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

        response.Type.Should().Be(BifrostMessageType.Result, string.Join(" | ", response.Errors));
        var codes = response.Errors.Select((_, i) => i < response.ErrorCodes.Count ? response.ErrorCodes[i] : "").ToArray();
        if (response.Payload.Length == 0)
            return new Answer(response.Errors.Select((m, i) => new WireError(m, codes[i], "")).ToArray(), null);
        var answer = Parse(response.Payload, codes);
        answer.Errors.Select(e => e.Message).Should().Equal(response.Errors, "the payload's errors are the envelope's");
        return answer;
    }

    private static Answer Parse(byte[] body, string[]? envelopeCodes)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var errors = new List<WireError>();
        if (root.TryGetProperty("errors", out var list))
        {
            foreach (var error in list.EnumerateArray())
            {
                var code = error.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var c)
                    ? c.GetString() ?? "" : "";
                if (envelopeCodes is not null)
                    code.Should().Be(envelopeCodes[errors.Count], "the payload's code is the envelope's");
                var path = error.TryGetProperty("path", out var p) ? p.GetRawText() : "";
                errors.Add(new WireError(error.GetProperty("message").GetString() ?? "", code, path));
            }
        }
        var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d.GetRawText() : null;
        return new Answer(errors, data);
    }

    // ---- database -----------------------------------------------------------

    private async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>Every row the writes could touch, and the store's size, as one comparable string.</summary>
    private async Task<string> StateAsync()
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT 'notes:' || group_concat(title, ',') FROM (SELECT title FROM notes ORDER BY id) " +
            "UNION ALL SELECT 'ledger:' || group_concat(name, ',') FROM (SELECT name FROM ledger ORDER BY id) " +
            "UNION ALL SELECT 'records:' || count(*) FROM operation_ids";
        var parts = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            parts.Add(reader.GetString(0));
        return string.Join(" ", parts);
    }
}
