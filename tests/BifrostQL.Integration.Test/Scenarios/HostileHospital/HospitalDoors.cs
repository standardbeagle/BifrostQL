using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Grpc;
using BifrostQL.Server.Grpc;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>What a front door answered for "read this whole table as this caller".</summary>
internal sealed record DoorRead(bool Denied, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows, string? Detail = null)
{
    public static DoorRead Refused(string detail) => new(true, Array.Empty<IReadOnlyDictionary<string, object?>>(), detail);
}

/// <summary>The six front doors the scenario attacks.</summary>
public enum Door
{
    GraphQl,
    Pgwire,
    Resp,
    Grpc,
    OData,
    Mcp,
}

/// <summary>
/// Real clients for every front door of a <see cref="HospitalHost"/>: HttpClient for GraphQL and
/// OData, Npgsql for pgwire, a raw RESP2 client over TLS, a Grpc.Net channel speaking the published
/// contract, and the MCP SDK client over Streamable HTTP.
/// </summary>
internal sealed class HospitalDoors : IAsyncDisposable
{
    private readonly HospitalHost _host;
    private readonly HttpClient _http;
    private readonly GrpcChannel _grpc;
    private readonly Dictionary<string, McpClient> _mcp = new();
    private GrpcContract? _contract;

    public HospitalDoors(HospitalHost host)
    {
        _host = host;
        _http = new HttpClient { BaseAddress = host.HttpBase, Timeout = TimeSpan.FromSeconds(60) };
        _grpc = GrpcChannel.ForAddress($"http://127.0.0.1:{host.GrpcPort}");
    }

    public HospitalHost Host => _host;

    public Task<DoorRead> ReadAsync(Door door, HospitalCaller caller, string table) => door switch
    {
        Door.GraphQl => GraphQlReadAsync(caller, table),
        Door.Pgwire => PgwireReadAsync(caller, table),
        Door.Resp => RespReadAsync(caller, table),
        Door.Grpc => GrpcReadAsync(caller, table),
        Door.OData => ODataReadAsync(caller, table),
        Door.Mcp => McpReadAsync(caller, table),
        _ => throw new ArgumentOutOfRangeException(nameof(door)),
    };

    // ================================================================== GraphQL

    public async Task<JsonDocument> GraphQlAsync(HospitalCaller caller, string query, object? variables = null,
        IDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _host.Token(caller));
        foreach (var (k, v) in headers ?? new Dictionary<string, string>())
            request.Headers.Add(k, v);
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.BadRequest))
            throw new InvalidOperationException($"GraphQL answered {(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text);
    }

    public static string? ErrorCode(JsonDocument doc)
        => doc.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0
            ? errors[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var code) ? code.GetString() : "NO_CODE"
            : null;

    public static string ErrorText(JsonDocument doc)
        => doc.RootElement.TryGetProperty("errors", out var errors) ? errors.GetRawText() : "";

    /// <summary>The first error's message, decoded (raw JSON escapes apostrophes), or "" with no error.</summary>
    public static string ErrorMessage(JsonDocument doc)
        => doc.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0
            ? errors[0].GetProperty("message").GetString() ?? ""
            : "";

    private async Task<DoorRead> GraphQlReadAsync(HospitalCaller caller, string table)
    {
        var cols = string.Join(" ", HospitalOracle.Columns[table]);
        using var doc = await GraphQlAsync(caller, $"{{ {table}(limit: 5000) {{ data {{ {cols} }} }} }}");
        if (ErrorCode(doc) is { } code)
            return code == "ACCESS_DENIED" ? DoorRead.Refused(ErrorText(doc)) : throw new InvalidOperationException(ErrorText(doc));
        return new DoorRead(false, JsonRows(doc.RootElement.GetProperty("data").GetProperty(table).GetProperty("data")));
    }

    public static List<IReadOnlyDictionary<string, object?>> JsonRows(JsonElement array)
        => array.EnumerateArray().Select(r => (IReadOnlyDictionary<string, object?>)r.EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.OrdinalIgnoreCase)).ToList();

    // ================================================================== pgwire (Npgsql)

    private readonly Dictionary<string, NpgsqlDataSource> _pg = new();

    /// <summary>
    /// A real Npgsql connection to the pgwire door as <paramref name="caller"/>: TLS required, SCRAM,
    /// and type loading off (pgwire answers a SELECT subset, not Npgsql's pg_type bootstrap join).
    /// </summary>
    public NpgsqlConnection PgConnection(HospitalCaller caller)
    {
        if (!_pg.TryGetValue(caller.Key, out var source))
        {
            var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = _host.PgPort,
                Username = caller.Key,
                Password = HospitalIdentity.Password,
                Database = "bifrost",
                SslMode = SslMode.Require,
                Pooling = false,
                Timeout = 30,
                CommandTimeout = 30,
            }.ConnectionString);
            builder.ConfigureTypeLoading(t => t.EnableTypeLoading(false));
            builder.UseSslClientAuthenticationOptionsCallback(o => o.RemoteCertificateValidationCallback = (_, _, _, _) => true);
            _pg[caller.Key] = source = builder.Build();
        }
        return source.CreateConnection();
    }

    public async Task<(string? SqlState, List<IReadOnlyDictionary<string, object?>> Rows)> PgQueryAsync(HospitalCaller caller, string sql)
    {
        await using var conn = PgConnection(caller);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn) { AllResultTypesAreUnknown = true };
        // pgwire serves TEXT result format only (0A000 for binary), and Npgsql asks for binary unless every
        // result type is "unknown": values arrive as strings and the oracle compares canonical text.
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return (null, rows);
        }
        catch (PostgresException ex)
        {
            return (ex.SqlState + " " + ex.MessageText, rows);
        }
    }

    private async Task<DoorRead> PgwireReadAsync(HospitalCaller caller, string table)
    {
        var (state, rows) = await PgQueryAsync(caller, $"SELECT {string.Join(", ", HospitalOracle.Columns[table])} FROM {(table.EndsWith("_notes") && _host.Schema.HasSchemas ? _host.Schema.Qualified(table) : table)}");
        if (state is null)
            return new DoorRead(false, rows);
        // A table the caller may not read is invisible: "does not exist", exactly as a missing table.
        return state.StartsWith("42601", StringComparison.Ordinal) && state.Contains("does not exist", StringComparison.Ordinal)
            || state.StartsWith("42501", StringComparison.Ordinal)
            ? DoorRead.Refused(state)
            : throw new InvalidOperationException("pgwire: " + state);
    }

    // ================================================================== RESP

    public Task<RespTestClient> RespAsync(HospitalCaller caller)
        => RespTestClient.ConnectAsync(_host.RespPort, caller.Key, HospitalIdentity.Password);

    public static async Task<(RespReply? Error, List<string> Keys)> ScanAllAsync(RespTestClient resp, string table)
    {
        var keys = new List<string>();
        var cursor = "0";
        do
        {
            var reply = await resp.SendAsync("SCAN", cursor, "MATCH", table + ":*", "COUNT", "5");
            if (reply.IsError) return (reply, keys);
            cursor = reply.Items![0].Text!;
            keys.AddRange(reply.Items[1].Items!.Select(k => k.Text!));
        } while (cursor != "0");
        return (null, keys);
    }

    private async Task<DoorRead> RespReadAsync(HospitalCaller caller, string table)
    {
        await using var resp = await RespAsync(caller);
        var (error, keys) = await ScanAllAsync(resp, table);
        if (error is not null)
            return error.Text!.StartsWith("ERR unknown table", StringComparison.Ordinal)
                ? DoorRead.Refused(error.Text)
                : throw new InvalidOperationException("RESP: " + error.Text);
        keys.Should().OnlyHaveUniqueItems("SCAN pages visit every key once");
        if (keys.Count == 0)
            return new DoorRead(false, Array.Empty<IReadOnlyDictionary<string, object?>>());
        var mget = await resp.SendAsync(new[] { "MGET" }.Concat(keys).ToArray());
        if (mget.IsError) throw new InvalidOperationException("RESP MGET: " + mget.Text);
        var rows = mget.Items!.Select(item =>
        {
            item.Text.Should().NotBeNull("every key SCAN emitted reads back with MGET");
            using var doc = JsonDocument.Parse(item.Text!);
            return (IReadOnlyDictionary<string, object?>)doc.RootElement.EnumerateObject()
                .ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        }).ToList();
        return new DoorRead(false, rows);
    }

    // ================================================================== gRPC

    private const string GrpcService = "bifrostql.BifrostQuery";
    private static readonly Marshaller<byte[]> Bytes = Marshallers.Create(v => v, b => b);

    public async Task<GrpcContract> ContractAsync()
    {
        if (_contract is not null) return _contract;
        var executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
        var model = await executor.GetModelAsync("/graphql");
        var visible = GrpcSchemaVisibility.ProjectAll(model);
        var manifest = GrpcFieldNumberManifest.Empty().Reconcile(visible);
        return _contract = GrpcSchemaGenerator.BuildContract(visible, manifest, includeWrites: true);
    }

    public Metadata GrpcAuth(HospitalCaller caller) => new() { { "authorization", "Bearer " + _host.Token(caller) } };

    public CallInvoker GrpcInvoker => _grpc.CreateCallInvoker();

    /// <summary>One List page: rows plus the next page token.</summary>
    public async Task<(List<IReadOnlyDictionary<string, object?>> Rows, string NextToken)> GrpcListPageAsync(
        HospitalCaller caller, string table, string? pageToken = null, string? filter = null, int? pageSize = null)
    {
        var contract = await ContractAsync();
        var request = new GrpcRequestBuilder();
        if (filter is not null) request.String(1, filter);
        if (pageSize is not null) request.Int32(3, pageSize.Value);
        if (pageToken is not null) request.String(4, pageToken);
        var method = new Method<byte[], byte[]>(MethodType.Unary, GrpcService, $"List{table}", Bytes, Bytes);
        var response = await GrpcInvoker.AsyncUnaryCall(method, null, new CallOptions(GrpcAuth(caller)), request.ToArray());
        var rowMessage = contract.Messages.Single(m => m.Name == $"{table}Row");
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        var next = "";
        var input = new CodedInputStream(response);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = (int)(tag >> 3);
            if (field == 1) rows.Add(GrpcWireClient.DecodeRow(rowMessage, input.ReadBytes().ToByteArray()));
            else if (field == 2) next = input.ReadString();
            else input.SkipLastField();
        }
        return (rows, next);
    }

    private async Task<DoorRead> GrpcReadAsync(HospitalCaller caller, string table)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        string? token = null;
        try
        {
            do
            {
                var (page, next) = await GrpcListPageAsync(caller, table, token);
                rows.AddRange(page);
                token = next.Length == 0 ? null : next;
            } while (token is not null);
        }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound or StatusCode.Unimplemented)
        {
            return DoorRead.Refused($"{ex.StatusCode} {ex.Status.Detail}");
        }
        // proto3 scalars carry no presence: a masked (null) column arrives absent. Fill it as null
        // only for columns the row message declares, so a column the door dropped still fails.
        var contract = await ContractAsync();
        var declared = contract.Messages.Single(m => m.Name == $"{table}Row").Fields.Select(f => f.Name).ToList();
        return new DoorRead(false, rows.Select(r =>
        {
            var full = new Dictionary<string, object?>(r, StringComparer.OrdinalIgnoreCase);
            foreach (var name in declared)
                full.TryAdd(name, null);
            return (IReadOnlyDictionary<string, object?>)full;
        }).ToList());
    }

    /// <summary>Calls a unary write RPC (Insert/Update/Delete) and returns affected_rows.</summary>
    public async Task<long> GrpcWriteAsync(HospitalCaller caller, string verb, string table, IReadOnlyDictionary<string, object?> values)
    {
        var contract = await ContractAsync();
        var message = contract.Messages.SingleOrDefault(m => m.Name == $"{verb}{table}Request")
            ?? throw new InvalidOperationException($"No {verb}{table}Request in the contract: "
                + string.Join(", ", contract.Messages.Select(m => m.Name).Where(n => n.StartsWith(verb, StringComparison.Ordinal))));
        var request = new GrpcRequestBuilder();
        foreach (var field in message.Fields)
            if (values.TryGetValue(field.Name, out var value) && value is not null)
                request.Scalar(field.Number, field.Scalar!.Value, value);
        var method = new Method<byte[], byte[]>(MethodType.Unary, GrpcService, $"{verb}{table}", Bytes, Bytes);
        var response = await GrpcInvoker.AsyncUnaryCall(method, null, new CallOptions(GrpcAuth(caller)), request.ToArray());
        var input = new CodedInputStream(response);
        long affected = 0;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if ((tag >> 3) == 1) affected = input.ReadInt64();
            else input.SkipLastField();
        }
        return affected;
    }

    // ================================================================== OData

    public async Task<(HttpStatusCode Status, JsonDocument? Body)> ODataGetAsync(HospitalCaller caller, string relativeUrl)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _host.Token(caller));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length > 0 && text.TrimStart().StartsWith('{') ? JsonDocument.Parse(text) : null);
    }

    private async Task<DoorRead> ODataReadAsync(HospitalCaller caller, string table)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        string? url = $"/odata/{table}?$select={string.Join(",", HospitalOracle.Columns[table])}";
        while (url is not null)
        {
            var (status, body) = await ODataGetAsync(caller, url);
            if (status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                return DoorRead.Refused($"{(int)status} {body?.RootElement.GetRawText()}");
            status.Should().Be(HttpStatusCode.OK, body?.RootElement.GetRawText());
            rows.AddRange(JsonRows(body!.RootElement.GetProperty("value")));
            url = body.RootElement.TryGetProperty("@odata.nextLink", out var next) ? new Uri(next.GetString()!).PathAndQuery : null;
        }
        return new DoorRead(false, rows.Select(r => (IReadOnlyDictionary<string, object?>)r
            .Where(kv => !kv.Key.StartsWith('@')).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)).ToList());
    }

    // ================================================================== MCP

    public async Task<McpClient> McpAsync(HospitalCaller caller)
    {
        if (_mcp.TryGetValue(caller.Key, out var existing)) return existing;
        var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(_host.HttpBase, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + _host.Token(caller) },
        }));
        _mcp[caller.Key] = client;
        return client;
    }

    public async Task<(bool IsError, string Text, JsonElement? Structured)> McpCallAsync(HospitalCaller caller, string tool,
        Dictionary<string, object?> args)
    {
        var client = await McpAsync(caller);
        var result = await client.CallToolAsync(tool, args);
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        return (result.IsError == true, text, result.StructuredContent);
    }

    /// <summary>The table name MCP addresses: its database name, schema-qualified where it is ambiguous.</summary>
    public string McpTable(string logical) => _host.Schema.HasSchemas && logical is "clinical_notes" or "billing_notes"
        ? _host.Schema.Qualified(logical)
        : logical;

    private async Task<DoorRead> McpReadAsync(HospitalCaller caller, string table)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        var args = new Dictionary<string, object?>
        {
            ["table"] = McpTable(table),
            ["fields"] = HospitalOracle.Columns[table],
            ["page"] = new Dictionary<string, object?> { ["limit"] = 7 },
        };
        while (true)
        {
            var (isError, text, structured) = await McpCallAsync(caller, "bifrost_query", args);
            if (isError)
                return text.Contains("not found", StringComparison.OrdinalIgnoreCase)
                       || text.Contains("denied", StringComparison.OrdinalIgnoreCase)
                       || text.Contains("Unknown table", StringComparison.OrdinalIgnoreCase)
                    ? DoorRead.Refused(text)
                    : throw new InvalidOperationException("MCP: " + text);
            rows.AddRange(JsonRows(structured!.Value.GetProperty("rows")));
            if (!structured.Value.TryGetProperty("nextCursor", out var cursor) || cursor.ValueKind != JsonValueKind.String)
                break;
            args = new Dictionary<string, object?> { ["page"] = new Dictionary<string, object?> { ["cursor"] = cursor.GetString() } };
        }
        return new DoorRead(false, rows);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _mcp.Values)
            await client.DisposeAsync();
        foreach (var source in _pg.Values)
            await source.DisposeAsync();
        _grpc.Dispose();
        _http.Dispose();
    }
}

/// <summary>Protobuf request encoding for the dynamically published gRPC contract (no compiled stubs).</summary>
internal sealed class GrpcRequestBuilder
{
    private readonly MemoryStream _buffer = new();
    private readonly CodedOutputStream _out;

    public GrpcRequestBuilder() => _out = new CodedOutputStream(_buffer, leaveOpen: true);

    private void Tag(int field, int wire) => _out.WriteTag(field, (WireFormat.WireType)wire);

    public GrpcRequestBuilder String(int field, string value) { Tag(field, 2); _out.WriteString(value); return this; }
    public GrpcRequestBuilder Int32(int field, int value) { Tag(field, 0); _out.WriteInt32(value); return this; }

    public GrpcRequestBuilder Scalar(int field, GrpcScalarKind kind, object value)
    {
        switch (kind)
        {
            case GrpcScalarKind.Int32: Tag(field, 0); _out.WriteInt32(Convert.ToInt32(value, CultureInfo.InvariantCulture)); break;
            case GrpcScalarKind.Int64: Tag(field, 0); _out.WriteInt64(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case GrpcScalarKind.UInt64: Tag(field, 0); _out.WriteUInt64(Convert.ToUInt64(value, CultureInfo.InvariantCulture)); break;
            case GrpcScalarKind.Bool: Tag(field, 0); _out.WriteBool(Convert.ToBoolean(value, CultureInfo.InvariantCulture)); break;
            case GrpcScalarKind.Double: Tag(field, 1); _out.WriteDouble(Convert.ToDouble(value, CultureInfo.InvariantCulture)); break;
            case GrpcScalarKind.Float: Tag(field, 5); _out.WriteFloat(Convert.ToSingle(value, CultureInfo.InvariantCulture)); break;
            case GrpcScalarKind.Bytes: Tag(field, 2); _out.WriteBytes(ByteString.CopyFrom(value as byte[] ?? Convert.FromBase64String((string)value))); break;
            case GrpcScalarKind.Timestamp:
                Tag(field, 2);
                _out.WriteMessage(Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(value switch
                {
                    DateTimeOffset dto => dto.UtcDateTime,
                    DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
                    _ => DateTimeOffset.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal).UtcDateTime,
                }));
                break;
            default: Tag(field, 2); _out.WriteString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""); break;
        }
        return this;
    }

    public byte[] ToArray()
    {
        _out.Flush();
        return _buffer.ToArray();
    }
}
