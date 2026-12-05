using System.Globalization;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Grpc;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>GraphQL over HTTP against the museum host.</summary>
public sealed class MuseumGraphQl(MuseumHost host) : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri($"http://127.0.0.1:{host.HttpPort}"), Timeout = TimeSpan.FromMinutes(2) };

    public async Task<JsonElement> PostAsync(string query, object? variables = null)
    {
        var body = JsonSerializer.Serialize(new { query, variables });
        using var response = await _http.PostAsync(MuseumHost.Endpoint, new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    /// <summary>Posts and fails with the server's error text when the reply carries any error.</summary>
    public async Task<JsonElement> DataAsync(string query, object? variables = null)
    {
        var reply = await PostAsync(query, variables);
        if (reply.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            throw new InvalidOperationException($"GraphQL errors for `{Shorten(query)}`: {errors}");
        return reply.GetProperty("data");
    }

    public async Task<string> GetAsync(string relative)
    {
        using var response = await _http.GetAsync(relative);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)response.StatusCode} for {relative}: {Shorten(text)}");
        return text;
    }

    public async Task<(int Status, string Body)> GetRawAsync(string relative)
    {
        using var response = await _http.GetAsync(relative);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    internal static string Shorten(string text) => text.Length <= 600 ? text : text[..600] + "…";

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// A raw RESP2 client: commands as arrays of bulk strings, replies decoded by hand, so the bytes
/// on the wire are exactly what a Redis client sends.
/// </summary>
public sealed class MuseumResp : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly Stream _stream;
    private readonly BufferedStream _reader;

    private MuseumResp(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _reader = new BufferedStream(_stream, 64 * 1024);
    }

    public static async Task<MuseumResp> ConnectAsync(int port)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", port);
        var client = new MuseumResp(tcp);
        var auth = await client.CommandAsync("AUTH", MuseumHost.User, MuseumHost.Password);
        if (auth is not string { } ok || ok != "OK")
            throw new InvalidOperationException($"AUTH failed: {auth}");
        return client;
    }

    /// <summary>Sends one command; returns string (simple), byte[] (bulk), long, null, object?[] (array) or throws on -ERR.</summary>
    public async Task<object?> CommandAsync(params string[] args)
    {
        var sb = new MemoryStream();
        void W(string s) { var b = Encoding.UTF8.GetBytes(s); sb.Write(b); }
        W($"*{args.Length}\r\n");
        foreach (var arg in args)
        {
            var bytes = Encoding.UTF8.GetBytes(arg);
            W($"${bytes.Length}\r\n");
            sb.Write(bytes);
            W("\r\n");
        }
        await _stream.WriteAsync(sb.ToArray());
        await _stream.FlushAsync();
        var reply = await ReadAsync();
        if (reply is RespError error)
            throw new InvalidOperationException($"RESP {args[0]} {string.Join(' ', args.Skip(1).Select(a => a.Length > 80 ? a[..80] : a))}: -{error.Message}");
        return reply;
    }

    public async Task<string?> GetAsync(string key)
        => await CommandAsync("GET", key) is byte[] bytes ? Encoding.UTF8.GetString(bytes) : null;

    public async Task<IReadOnlyList<string?>> MGetAsync(IEnumerable<string> keys)
    {
        var reply = (object?[])(await CommandAsync(["MGET", .. keys]))!;
        return reply.Select(r => r is byte[] b ? Encoding.UTF8.GetString(b) : null).ToList();
    }

    public async Task<IReadOnlyList<string>> ScanAllAsync(string table, int count)
    {
        var keys = new List<string>();
        var cursor = "0";
        do
        {
            var page = (object?[])(await CommandAsync("SCAN", cursor, "MATCH", $"{table}:*", "COUNT", count.ToString(CultureInfo.InvariantCulture)))!;
            cursor = Encoding.UTF8.GetString((byte[])page[0]!);
            keys.AddRange(((object?[])page[1]!).Select(k => Encoding.UTF8.GetString((byte[])k!)));
        }
        while (cursor != "0");
        return keys;
    }

    private sealed record RespError(string Message);

    private async Task<object?> ReadAsync()
    {
        var line = await ReadLineAsync();
        var payload = line[1..];
        switch (line[0])
        {
            case '+': return payload;
            case '-': return new RespError(payload);
            case ':': return long.Parse(payload, CultureInfo.InvariantCulture);
            case '_': return null;
            case '$':
            {
                var length = int.Parse(payload, CultureInfo.InvariantCulture);
                if (length < 0) return null;
                var buffer = new byte[length + 2];
                await _reader.ReadExactlyAsync(buffer);
                return buffer[..length];
            }
            case '*':
            {
                var count = int.Parse(payload, CultureInfo.InvariantCulture);
                if (count < 0) return null;
                var items = new object?[count];
                for (var i = 0; i < count; i++) items[i] = await ReadAsync();
                return items;
            }
            default: throw new InvalidOperationException($"unexpected RESP reply '{line}'");
        }
    }

    private async Task<string> ReadLineAsync()
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            await _reader.ReadExactlyAsync(one);
            if (one[0] == '\r')
            {
                await _reader.ReadExactlyAsync(one);
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(one[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync();
        _tcp.Dispose();
    }
}

/// <summary>pgwire through Npgsql, the real PostgreSQL driver.</summary>
public static class MuseumPg
{
    public static string ConnectionString(MuseumHost host) =>
        $"Host=127.0.0.1;Port={host.PgPort};Username={MuseumHost.User};Password={MuseumHost.Password};Database=museum;" +
        "SSL Mode=Require;Server Compatibility Mode=NoTypeLoading;Pooling=false;Timeout=30;Command Timeout=120";

    /// <summary>Runs <paramref name="sql"/>; text format (<c>AllResultTypesAreUnknown</c>) returns every value as the server's text.</summary>
    public static async Task<List<Dictionary<string, object?>>> QueryAsync(MuseumHost host, string sql, bool text, params object[] parameters)
    {
        await using var conn = new NpgsqlConnection(ConnectionString(host));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn) { AllResultTypesAreUnknown = text };
        foreach (var p in parameters) cmd.Parameters.Add(new NpgsqlParameter { Value = p });
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }
}

/// <summary>gRPC over a real h2c channel to the gRPC listener, decoded from the public contract.</summary>
internal sealed class MuseumGrpc : IDisposable
{
    private readonly GrpcChannel _channel;
    public GrpcWireClient Client { get; }
    public GrpcContract Contract { get; }

    private MuseumGrpc(GrpcChannel channel, GrpcContract contract)
    {
        _channel = channel;
        Contract = contract;
        Client = new GrpcWireClient(channel.CreateCallInvoker(), contract);
    }

    public static async Task<MuseumGrpc> ConnectAsync(MuseumHost host)
    {
        var executor = host.Services.GetRequiredService<IQueryIntentExecutor>();
        var model = await executor.GetModelAsync(MuseumHost.Endpoint);
        var visible = GrpcSchemaVisibility.ProjectAll(model);
        var manifest = GrpcFieldNumberManifest.Empty().Reconcile(visible);
        var contract = GrpcSchemaGenerator.BuildContract(visible, manifest, false);
        var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{host.GrpcPort}", new GrpcChannelOptions
        {
            MaxReceiveMessageSize = 16 * 1024 * 1024,
        });
        return new MuseumGrpc(channel, contract);
    }

    public GrpcMessage Row(string table) => Contract.Messages.Single(m => m.Name == $"{table}Row");

    public void Dispose() => _channel.Dispose();
}

/// <summary>The MCP <c>bifrost_query</c> tool over Streamable HTTP with the curator's bearer.</summary>
public sealed class MuseumMcp : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly McpClient _client;

    private MuseumMcp(HttpClient http, McpClient client)
    {
        _http = http;
        _client = client;
    }

    public static async Task<MuseumMcp> ConnectAsync(MuseumHost host)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"http://127.0.0.1:{host.HttpPort}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {MuseumHost.McpToken}" },
        }, http);
        var client = await McpClient.CreateAsync(transport);
        return new MuseumMcp(http, client);
    }

    public async Task<JsonElement> QueryAsync(string table, object? filter = null, int limit = 200)
    {
        var args = new Dictionary<string, object?> { ["table"] = table, ["detail"] = "full", ["page"] = new { limit } };
        if (filter is not null) args["filter"] = filter;
        var result = await _client.CallToolAsync("bifrost_query", args);
        if (result.IsError == true)
            throw new InvalidOperationException("MCP bifrost_query failed: " + result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        return result.StructuredContent!.Value;
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        _http.Dispose();
    }
}

/// <summary>The binary WebSocket front door: one protobuf-framed request, chunked replies reassembled and acknowledged.</summary>
public static class MuseumWs
{
    public static async Task<JsonElement> QueryAsync(MuseumHost host, string query)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.HttpPort}/bifrost-ws"), CancellationToken.None);
        var request = new BifrostMessage { RequestId = 1, Type = BifrostMessageType.Query, Query = query };
        await socket.SendAsync(request.ToBytes(), WebSocketMessageType.Binary, true, CancellationToken.None);

        byte[]? assembled = null;
        var chunks = new SortedDictionary<uint, byte[]>();
        while (assembled is null)
        {
            var message = BifrostMessage.FromBytes(await ReceiveFrameAsync(socket));
            switch (message.Type)
            {
                case BifrostMessageType.Result:
                    assembled = message.Payload;
                    break;
                case BifrostMessageType.Error:
                    throw new InvalidOperationException($"binary WS error {message.ErrorCode}: {string.Join(" | ", message.Errors)}");
                case BifrostMessageType.Chunk:
                    chunks[message.ChunkSequence] = message.Payload;
                    var ack = new BifrostMessage { RequestId = message.RequestId, Type = BifrostMessageType.ChunkAck, ChunkSequence = message.ChunkSequence };
                    await socket.SendAsync(ack.ToBytes(), WebSocketMessageType.Binary, true, CancellationToken.None);
                    // The chunks carry the whole serialized Result message, envelope included.
                    if (chunks.Count == message.ChunkTotal)
                        assembled = BifrostMessage.FromBytes(chunks.Values.SelectMany(b => b).ToArray()).Payload;
                    break;
            }
        }
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        using var doc = JsonDocument.Parse(assembled);
        if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            throw new InvalidOperationException($"binary WS GraphQL errors: {errors}");
        return doc.RootElement.GetProperty("data").Clone();
    }

    private static async Task<byte[]> ReceiveFrameAsync(ClientWebSocket socket)
    {
        var buffer = new byte[256 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        return ms.ToArray();
    }
}
