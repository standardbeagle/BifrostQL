using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BifrostQL.Integration.Test.Grpc;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>Bound for every single wire exchange: nothing in the scenario may hang.</summary>
internal static class Bounds
{
    public static readonly TimeSpan Call = TimeSpan.FromSeconds(30);
}

// ============================================================================ pgwire (Npgsql)

internal static class Pg
{
    /// <summary>
    /// A connection to the pgwire front door. Pooling is off (each test owns its sessions) and
    /// type loading is off: the front door emulates the catalog a BI tool reads, not Npgsql's
    /// full type-loading query. With no pool the data source holds nothing to dispose.
    /// </summary>
    public static NpgsqlConnection Connection(ChaosHost host, ChaosHost.Persona persona,
        Microsoft.Extensions.Logging.ILoggerFactory? clientLog = null)
    {
        var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = host.Ports.Pg,
            Username = persona.User,
            Password = persona.Password,
            Database = "game",
            SslMode = SslMode.Require,
            Pooling = false,
            Timeout = 15,
            CommandTimeout = 30,
        }.ConnectionString);
        builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
        if (clientLog is not null)
            builder.UseLoggerFactory(clientLog);
        return builder.Build().CreateConnection();
    }

    public static async Task<NpgsqlConnection> OpenAsync(ChaosHost host, ChaosHost.Persona persona,
        Microsoft.Extensions.Logging.ILoggerFactory? clientLog = null)
    {
        var conn = Connection(host, persona, clientLog);
        await conn.OpenAsync().WaitAsync(Bounds.Call);
        return conn;
    }

    /// <summary>Rows as column→value maps, in the order the server sent them.</summary>
    public static async Task<List<Dictionary<string, object?>>> ReadAsync(NpgsqlCommand cmd)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await cmd.ExecuteReaderAsync().WaitAsync(Bounds.Call);
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public static async Task<List<Dictionary<string, object?>>> QueryAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = Command(sql, conn);
        return await ReadAsync(cmd);
    }

    /// <summary>
    /// A command that asks for TEXT results: the front door serves the text format only (a
    /// documented limit, 0A000 otherwise), so every value comes back as its text.
    /// </summary>
    public static NpgsqlCommand Command(string sql, NpgsqlConnection conn)
        => new(sql, conn) { AllResultTypesAreUnknown = true };
}

// ============================================================================ RESP (raw, pipelined)

/// <summary>
/// A raw RESP2 client over TCP: commands as arrays of bulk strings, several written before any
/// reply is read (pipelining), replies decoded independently of the server's codec.
/// </summary>
internal sealed class RespClient : IAsyncDisposable
{
    private readonly TcpClient _socket;
    private readonly NetworkStream _stream;
    private readonly BufferedStream _in;

    private RespClient(TcpClient socket)
    {
        _socket = socket;
        _stream = socket.GetStream();
        _in = new BufferedStream(_stream);
    }

    public static async Task<RespClient> ConnectAsync(ChaosHost host, ChaosHost.Persona persona)
    {
        var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, host.Ports.Resp).WaitAsync(Bounds.Call);
        var client = new RespClient(socket);
        var auth = await client.CallAsync("AUTH", persona.User, persona.Password);
        if (auth is not "OK")
            throw new InvalidOperationException("RESP AUTH failed: " + Describe(auth));
        return client;
    }

    public sealed record Error(string Message);

    public async Task<object?> CallAsync(params string[] command) => (await PipelineAsync(command))[0];

    /// <summary>Writes every command, then reads every reply, in order.</summary>
    public async Task<IReadOnlyList<object?>> PipelineAsync(params string[][] commands)
    {
        var buffer = new MemoryStream();
        foreach (var command in commands)
        {
            Write(buffer, $"*{command.Length}\r\n");
            foreach (var arg in command)
            {
                var bytes = Encoding.UTF8.GetBytes(arg);
                Write(buffer, $"${bytes.Length}\r\n");
                buffer.Write(bytes);
                Write(buffer, "\r\n");
            }
        }
        using var cts = new CancellationTokenSource(Bounds.Call);
        await _stream.WriteAsync(buffer.ToArray(), cts.Token);
        var replies = new List<object?>();
        foreach (var _ in commands)
            replies.Add(await ReadReplyAsync(cts.Token));
        return replies;
    }

    private async Task<object?> ReadReplyAsync(CancellationToken ct)
    {
        var line = await ReadLineAsync(ct);
        var payload = line[1..];
        switch (line[0])
        {
            case '+': return payload;
            case '-': return new Error(payload);
            case ':': return long.Parse(payload, CultureInfo.InvariantCulture);
            case '_': return null;
            case '$':
            {
                var length = int.Parse(payload, CultureInfo.InvariantCulture);
                if (length < 0) return null;
                var bytes = new byte[length + 2];
                await _in.ReadExactlyAsync(bytes, ct);
                return Encoding.UTF8.GetString(bytes, 0, length);
            }
            case '*':
            case '%':
            {
                var count = int.Parse(payload, CultureInfo.InvariantCulture);
                if (count < 0) return null;
                if (line[0] == '%') count *= 2;
                var items = new List<object?>(count);
                for (var i = 0; i < count; i++)
                    items.Add(await ReadReplyAsync(ct));
                return items;
            }
            default:
                throw new InvalidOperationException("Unexpected RESP reply: " + line);
        }
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            var read = await _in.ReadAsync(one, ct);
            if (read == 0) throw new EndOfStreamException("RESP connection closed");
            if (one[0] == '\n' && bytes.Count > 0 && bytes[^1] == '\r')
                return Encoding.UTF8.GetString(bytes.ToArray(), 0, bytes.Count - 1);
            bytes.Add(one[0]);
        }
    }

    private static void Write(Stream s, string text) => s.Write(Encoding.UTF8.GetBytes(text));

    public static string Describe(object? reply) => reply switch
    {
        null => "(nil)",
        Error e => "-" + e.Message,
        List<object?> items => "[" + string.Join(", ", items.Select(Describe)) + "]",
        _ => reply.ToString()!,
    };

    /// <summary>Every key a full SCAN walk over <paramref name="match"/> yields, following cursors to 0.</summary>
    public async Task<List<string>> ScanAllAsync(string match, int count = 2)
    {
        var keys = new List<string>();
        var cursor = "0";
        for (var page = 0; page < 1000; page++)
        {
            var reply = await CallAsync("SCAN", cursor, "MATCH", match, "COUNT", count.ToString(CultureInfo.InvariantCulture));
            if (reply is Error e)
                throw new RespErrorException(e.Message);
            var items = (List<object?>)reply!;
            cursor = (string)items[0]!;
            keys.AddRange(((List<object?>)items[1]!).Select(k => (string)k!));
            if (cursor == "0")
                return keys;
        }
        throw new InvalidOperationException("SCAN never finished");
    }

    public async ValueTask DisposeAsync()
    {
        await _in.DisposeAsync();
        _socket.Dispose();
    }
}

internal sealed class RespErrorException(string message) : Exception(message);

// ============================================================================ LDAP (raw BER)

/// <summary>
/// A minimal LDAPv3 client over TCP: simple bind and subtree search, BER encoded and decoded
/// here, independent of the server's codec.
/// </summary>
internal sealed class LdapClient : IAsyncDisposable
{
    private readonly TcpClient _socket;
    private readonly NetworkStream _stream;
    private int _messageId;

    private LdapClient(TcpClient socket)
    {
        _socket = socket;
        _stream = socket.GetStream();
    }

    public sealed record Entry(string Dn, IReadOnlyDictionary<string, string[]> Attributes);

    public sealed record SearchResult(int ResultCode, string Diagnostic, IReadOnlyList<Entry> Entries);

    public static async Task<LdapClient> BindAsync(ChaosHost host, ChaosHost.Persona persona)
    {
        var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, host.Ports.Ldap).WaitAsync(Bounds.Call);
        var client = new LdapClient(socket);
        var bind = Seq(0x60, Int(3), Octets(persona.LdapDn), Tlv(0x80, Encoding.UTF8.GetBytes(persona.Password)));
        await client.SendAsync(bind);
        using var cts = new CancellationTokenSource(Bounds.Call);
        var (_, op) = await client.ReadMessageAsync(cts.Token);
        if (op.Tag != 0x61)
            throw new InvalidOperationException($"LDAP: expected BindResponse, got 0x{op.Tag:x2}");
        var code = ReadInt(Children(op.Value)[0].Value);
        if (code != 0)
            throw new InvalidOperationException($"LDAP bind failed with resultCode {code}");
        return client;
    }

    /// <summary>Subtree search under <paramref name="baseDn"/> for <c>(objectClass=*)</c> or <c>(attr=value)</c>.</summary>
    public async Task<SearchResult> SearchAsync(string baseDn, string? equalityAttribute = null, string? equalityValue = null)
    {
        var filter = equalityAttribute is null
            ? Tlv(0x87, Encoding.UTF8.GetBytes("objectClass"))
            : Seq(0xA3, Octets(equalityAttribute), Octets(equalityValue!));
        var search = Seq(0x63,
            Octets(baseDn),
            Tlv(0x0A, new byte[] { 2 }),      // scope: wholeSubtree
            Tlv(0x0A, new byte[] { 0 }),      // derefAliases: never
            Int(0), Int(0),
            Tlv(0x01, new byte[] { 0 }),      // typesOnly: false
            filter,
            Seq(0x30));                       // attributes: all user attributes
        await SendAsync(search);
        var entries = new List<Entry>();
        using var cts = new CancellationTokenSource(Bounds.Call);
        while (true)
        {
            var (_, op) = await ReadMessageAsync(cts.Token);
            switch (op.Tag)
            {
                case 0x64:
                {
                    var parts = Children(op.Value);
                    var dn = Encoding.UTF8.GetString(parts[0].Value);
                    var attrs = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                    foreach (var attr in Children(parts[1].Value))
                    {
                        var pair = Children(attr.Value);
                        attrs[Encoding.UTF8.GetString(pair[0].Value)] =
                            Children(pair[1].Value).Select(v => Encoding.UTF8.GetString(v.Value)).ToArray();
                    }
                    entries.Add(new Entry(dn, attrs));
                    break;
                }
                case 0x73: // continuation reference: ignore
                    break;
                case 0x65:
                {
                    var parts = Children(op.Value);
                    return new SearchResult((int)ReadInt(parts[0].Value), Encoding.UTF8.GetString(parts[2].Value), entries);
                }
                default:
                    throw new InvalidOperationException($"LDAP: unexpected op 0x{op.Tag:x2}");
            }
        }
    }

    private async Task SendAsync(byte[] protocolOp)
    {
        var message = Seq(0x30, Int(++_messageId), protocolOp);
        using var cts = new CancellationTokenSource(Bounds.Call);
        await _stream.WriteAsync(message, cts.Token);
    }

    private readonly record struct Node(byte Tag, byte[] Value);

    private async Task<(int Id, Node Op)> ReadMessageAsync(CancellationToken ct)
    {
        var header = new byte[2];
        await _stream.ReadExactlyAsync(header, ct);
        int length = header[1];
        if ((length & 0x80) != 0)
        {
            var n = length & 0x7F;
            var lenBytes = new byte[n];
            await _stream.ReadExactlyAsync(lenBytes, ct);
            length = 0;
            foreach (var b in lenBytes) length = (length << 8) | b;
        }
        var body = new byte[length];
        await _stream.ReadExactlyAsync(body, ct);
        var parts = Children(body);
        return ((int)ReadInt(parts[0].Value), parts[1]);
    }

    private static List<Node> Children(byte[] data)
    {
        var nodes = new List<Node>();
        var i = 0;
        while (i < data.Length)
        {
            var tag = data[i++];
            int length = data[i++];
            if ((length & 0x80) != 0)
            {
                var n = length & 0x7F;
                length = 0;
                for (var k = 0; k < n; k++) length = (length << 8) | data[i++];
            }
            nodes.Add(new Node(tag, data.AsSpan(i, length).ToArray()));
            i += length;
        }
        return nodes;
    }

    private static long ReadInt(byte[] value)
    {
        long v = (sbyte)value[0];
        for (var i = 1; i < value.Length; i++) v = (v << 8) | value[i];
        return v;
    }

    private static byte[] Int(long value)
    {
        var bytes = new List<byte>();
        do
        {
            bytes.Insert(0, (byte)(value & 0xFF));
            value >>= 8;
        } while (value != 0 && value != -1);
        if ((bytes[0] & 0x80) != 0) bytes.Insert(0, 0);
        return Tlv(0x02, bytes.ToArray());
    }

    private static byte[] Octets(string s) => Tlv(0x04, Encoding.UTF8.GetBytes(s));

    private static byte[] Seq(byte tag, params byte[][] children) => Tlv(tag, children.SelectMany(c => c).ToArray());

    private static byte[] Tlv(byte tag, byte[] value)
    {
        var output = new List<byte> { tag };
        if (value.Length < 0x80)
            output.Add((byte)value.Length);
        else
        {
            var len = new List<byte>();
            var l = value.Length;
            while (l > 0) { len.Insert(0, (byte)(l & 0xFF)); l >>= 8; }
            output.Add((byte)(0x80 | len.Count));
            output.AddRange(len);
        }
        output.AddRange(value);
        return output.ToArray();
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            _stream.Write(new byte[] { 0x30, 0x05, 0x02, 0x01, (byte)(++_messageId & 0x7F), 0x42, 0x00 });
        }
        catch (IOException)
        {
        }
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

// ============================================================================ binary WebSocket

/// <summary>
/// The binary transport as a client speaks it: <see cref="BifrostMessage"/> frames over a real
/// <see cref="ClientWebSocket"/>. <see cref="QueryAsync"/> can send the request as client Chunk
/// frames (a chunked upload) instead of one Query frame.
/// </summary>
internal sealed class BinaryClient : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;
    private uint _nextId;

    private BinaryClient(ClientWebSocket socket) => _socket = socket;

    public static async Task<BinaryClient> ConnectAsync(ChaosHost host, ChaosHost.Persona persona)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(ChaosHost.PlayerHeader, persona.Header);
        using var cts = new CancellationTokenSource(Bounds.Call);
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Ports.Http}/bifrost-ws"), cts.Token);
        return new BinaryClient(socket);
    }

    /// <summary>The Result frame's JSON payload (the GraphQL response), or the Error frame's text as an "errors" document.</summary>
    public async Task<JsonDocument> QueryAsync(string query, int? uploadChunkBytes = null)
    {
        var id = ++_nextId;
        var frame = new BifrostMessage { RequestId = id, Type = BifrostMessageType.Query, Query = query }.ToBytes();
        using var cts = new CancellationTokenSource(Bounds.Call);
        if (uploadChunkBytes is { } size)
        {
            var total = (uint)((frame.Length + size - 1) / size);
            for (uint i = 0; i < total; i++)
            {
                var offset = (int)i * size;
                var slice = frame.AsSpan(offset, Math.Min(size, frame.Length - offset)).ToArray();
                var chunk = new BifrostMessage
                {
                    RequestId = id,
                    Type = BifrostMessageType.Chunk,
                    ChunkSequence = i,
                    ChunkTotal = total,
                    ChunkOffset = (ulong)offset,
                    TotalBytes = (ulong)frame.Length,
                    ChunkChecksum = ChunkSender.ComputeCrc32(slice),
                    Payload = slice,
                };
                await _socket.SendAsync(chunk.ToBytes(), WebSocketMessageType.Binary, true, cts.Token);
            }
        }
        else
        {
            await _socket.SendAsync(frame, WebSocketMessageType.Binary, true, cts.Token);
        }

        var chunks = new SortedDictionary<uint, byte[]>();
        while (true)
        {
            var message = await ReceiveAsync(cts.Token);
            if (message.RequestId != id)
                continue;
            switch (message.Type)
            {
                case BifrostMessageType.ChunkAck:
                    continue;
                case BifrostMessageType.Result:
                    return JsonDocument.Parse(message.Payload.Length > 0
                        ? message.Payload
                        : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { errors = message.Errors.Select(e => new { message = e }) })));
                case BifrostMessageType.Error:
                    return JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        errors = message.Errors.Select(e => new { message = e }),
                        code = message.ErrorCode,
                    }));
                case BifrostMessageType.Chunk:
                    chunks[message.ChunkSequence] = message.Payload;
                    var ack = new BifrostMessage { RequestId = id, Type = BifrostMessageType.ChunkAck, ChunkSequence = message.ChunkSequence };
                    await _socket.SendAsync(ack.ToBytes(), WebSocketMessageType.Binary, true, cts.Token);
                    if (chunks.Count == message.ChunkTotal)
                    {
                        var whole = BifrostMessage.FromBytes(chunks.Values.SelectMany(c => c).ToArray());
                        return JsonDocument.Parse(whole.Payload);
                    }
                    continue;
                default:
                    continue;
            }
        }
    }

    private async Task<BifrostMessage> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new WebSocketException("binary transport closed the connection: " + result.CloseStatusDescription);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return BifrostMessage.FromBytes(ms.ToArray());
        }
    }

    /// <summary>
    /// Waits for the server's close frame and answers it, as a browser does by itself. It never
    /// closes first: a server that sends no close when its host stops still holds the stop.
    /// </summary>
    public async Task AnswerCloseAsync()
    {
        using var cts = new CancellationTokenSource(Bounds.Call);
        var buffer = new byte[64 * 1024];
        while (_socket.State == WebSocketState.Open)
            await _socket.ReceiveAsync(buffer, cts.Token);
        if (_socket.State == WebSocketState.CloseReceived)
            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
        }
        _socket.Dispose();
    }
}

// ============================================================================ gRPC

/// <summary>
/// gRPC over a real HTTP/2 channel to the gRPC port. Reads reuse <see cref="GrpcWireClient"/>
/// (contract-driven, no compiled stubs); <see cref="InsertChatAsync"/> encodes the chat insert.
/// </summary>
internal sealed class GrpcClient : IDisposable
{
    private const string ServiceName = "bifrostql.BifrostQuery";
    private static readonly Marshaller<byte[]> Bytes = Marshallers.Create(v => v, b => b);
    private readonly GrpcChannel _channel;
    private readonly GrpcContract _contract;

    public GrpcClient(ChaosHost host)
    {
        _channel = GrpcChannel.ForAddress($"http://127.0.0.1:{host.Ports.Grpc}");
        _contract = host.GrpcContract;
        Reads = new GrpcWireClient(_channel.CreateCallInvoker(), _contract);
    }

    public GrpcWireClient Reads { get; }

    public static Metadata As(ChaosHost.Persona persona)
        => new() { { ChaosHost.PlayerHeader, persona.Header } };

    public static CallOptions Options(ChaosHost.Persona persona)
        => new(As(persona), deadline: DateTime.UtcNow.Add(Bounds.Call));

    public async Task<long> InsertChatAsync(ChaosHost.Persona persona, int id, string world, int playerId, string body)
    {
        var message = _contract.Messages.Single(m => m.Name == "Insertchat_logRequest");
        var values = new Dictionary<string, object?> { ["id"] = id, ["world_id"] = world, ["player_id"] = playerId, ["body"] = body };
        using var buffer = new MemoryStream();
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            foreach (var field in message.Fields)
            {
                if (!values.TryGetValue(field.Name, out var value))
                    continue;
                // Encode by the contract's declared type, not the CLR value: Postgres reports
                // "integer", which the gRPC type map (documented) carries as a proto string.
                switch (field.Scalar)
                {
                    case GrpcScalarKind.Int32:
                        output.WriteTag(field.Number, WireFormat.WireType.Varint);
                        output.WriteInt32(Convert.ToInt32(value, CultureInfo.InvariantCulture));
                        break;
                    case GrpcScalarKind.Int64:
                        output.WriteTag(field.Number, WireFormat.WireType.Varint);
                        output.WriteInt64(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                        break;
                    case GrpcScalarKind.String:
                        output.WriteTag(field.Number, WireFormat.WireType.LengthDelimited);
                        output.WriteString(Convert.ToString(value, CultureInfo.InvariantCulture)!);
                        break;
                    default:
                        throw new InvalidOperationException($"chat_log.{field.Name} is {field.Scalar}; the test encoder covers int and string");
                }
            }
        }
        var method = new Method<byte[], byte[]>(MethodType.Unary, ServiceName, "Insertchat_log", Bytes, Bytes);
        var response = await _channel.CreateCallInvoker().AsyncUnaryCall(method, null, Options(persona), buffer.ToArray());
        var decoded = GrpcWireClient.DecodeRow(_contract.Messages.Single(m => m.Name == "Insertchat_logResponse"), response);
        return decoded.TryGetValue("affected_rows", out var a) && a is not null ? Convert.ToInt64(a, CultureInfo.InvariantCulture) : 0;
    }

    public void Dispose() => _channel.Dispose();
}

// ============================================================================ MCP over HTTP

internal static class Mcp
{
    public static async Task<McpClient> ConnectAsync(ChaosHost host, ChaosHost.Persona persona)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"http://127.0.0.1:{host.Ports.Http}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + persona.Password },
        });
        using var cts = new CancellationTokenSource(Bounds.Call);
        return await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
    }

    /// <summary>bifrost_query with detail=full; the structured result, or the tool error text.</summary>
    public static async Task<(JsonElement? Result, string? Error)> QueryAsync(McpClient client, string table)
    {
        using var cts = new CancellationTokenSource(Bounds.Call);
        var result = await client.CallToolAsync("bifrost_query",
            new Dictionary<string, object?> { ["table"] = table, ["detail"] = "full", ["page"] = new Dictionary<string, object?> { ["limit"] = 200 } },
            cancellationToken: cts.Token);
        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        if (result.IsError == true)
            return (null, text ?? "(no text)");
        if (result.StructuredContent is { } structured)
            return (structured.Clone(), null);
        using var doc = JsonDocument.Parse(text!);
        return (doc.RootElement.Clone(), null);
    }
}
