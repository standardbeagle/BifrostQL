using System.Globalization;
using System.Text.Json;
using Grpc.Core;
using ModelContextProtocol.Client;
using Npgsql;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>One player row as a front door answered it. <see cref="Secret"/> is null when the door left the column out.</summary>
internal sealed record PlayerRow(int Id, string Handle, string? Secret, bool HasSecretField);

/// <summary>A front door's answer to "which players can I see": rows, or a refusal (error text).</summary>
internal sealed record DoorAnswer(string Door, IReadOnlyList<PlayerRow>? Rows, string? Refusal)
{
    public static DoorAnswer Refused(string door, string text) => new(door, null, text);

    public override string ToString() => Rows is null
        ? $"{Door}: REFUSED {Refusal}"
        : $"{Door}: [{string.Join(", ", Rows.Select(r => $"{r.Id}:{r.Handle}:{r.Secret ?? "-"}"))}]";
}

/// <summary>
/// One player's long-lived connections, one per front door, opened before the game master
/// changes anything and kept across reloads (the "open session" case every door must honour).
/// Each read asks the same question, "which players can I see, with their secret token", and
/// normalises the answer to <see cref="DoorAnswer"/>.
/// </summary>
internal sealed class PlayerSession : IAsyncDisposable
{
    public const string WideGraphQl = "{ players { data { id world_id handle secret_token } } }";
    public const string NarrowGraphQl = "{ players { data { id world_id handle } } }";

    private readonly ChaosHost _host;
    private NpgsqlConnection _pg = null!;
    private string? _lastPgError;
    private RespClient _resp = null!;
    private LdapClient _ldap = null!;
    private BinaryClient _binary = null!;
    private McpClient _mcp = null!;
    private GrpcClient _grpc = null!;

    private PlayerSession(ChaosHost host, ChaosHost.Persona persona)
    {
        _host = host;
        Persona = persona;
    }

    public ChaosHost.Persona Persona { get; }

    public static async Task<PlayerSession> OpenAsync(ChaosHost host, ChaosHost.Persona persona)
    {
        var s = new PlayerSession(host, persona);
        s._pg = await Pg.OpenAsync(host, persona);
        s._resp = await RespClient.ConnectAsync(host, persona);
        s._ldap = await LdapClient.BindAsync(host, persona);
        s._binary = await BinaryClient.ConnectAsync(host, persona);
        s._mcp = await Mcp.ConnectAsync(host, persona);
        s._grpc = new GrpcClient(host);
        return s;
    }

    /// <summary>Every door's answer, asked on this session's open connections.</summary>
    public async Task<IReadOnlyList<DoorAnswer>> AskEveryDoorAsync(bool chunkedUpload = false)
        => new[]
        {
            await GraphQlAsync(WideGraphQl),
            await GraphQlAsync(NarrowGraphQl),
            await BinaryAsync(WideGraphQl, chunkedUpload),
            await PgAsync("SELECT id, handle, secret_token FROM players"),
            await PgAsync("SELECT * FROM players"),
            await RespAsync(),
            await LdapAsync(),
            await GrpcListAsync(),
            await GrpcStreamAsync(),
            await McpAsync(),
        };

    public async Task<DoorAnswer> GraphQlAsync(string query)
    {
        var door = query == WideGraphQl ? "graphql(wide)" : "graphql(narrow)";
        using var doc = await _host.GraphQlAsync(Persona, query);
        return FromGraphQl(door, doc);
    }

    public async Task<DoorAnswer> BinaryAsync(string query, bool chunkedUpload)
    {
        using var doc = await _binary.QueryAsync(query, chunkedUpload ? 16 : null);
        return FromGraphQl(chunkedUpload ? "binary(chunked)" : "binary", doc);
    }

    public static DoorAnswer FromGraphQl(string door, JsonDocument doc)
    {
        var root = doc.RootElement;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            // A refusal must carry no rows at all: a mixed answer (data AND errors) is reported as rows.
            if (!root.TryGetProperty("data", out var d) || d.ValueKind == JsonValueKind.Null
                || !d.TryGetProperty("players", out var p) || p.ValueKind == JsonValueKind.Null)
                return DoorAnswer.Refused(door, errors.GetRawText());
        }
        var rows = root.GetProperty("data").GetProperty("players").GetProperty("data").EnumerateArray()
            .Select(r =>
            {
                var has = r.TryGetProperty("secret_token", out var tok);
                return new PlayerRow(r.GetProperty("id").GetInt32(), r.GetProperty("handle").GetString()!,
                    has && tok.ValueKind == JsonValueKind.String ? tok.GetString() : null, has);
            }).ToList();
        return new DoorAnswer(door, rows, null);
    }

    public async Task<DoorAnswer> PgAsync(string sql)
    {
        var door = sql.Contains('*') ? "pgwire(star)" : "pgwire(explicit)";
        try
        {
            var rows = await Pg.QueryAsync(_pg, sql);
            return new DoorAnswer(door, rows.Select(r => new PlayerRow(
                Convert.ToInt32(r["id"], CultureInfo.InvariantCulture), (string)r["handle"]!,
                r.TryGetValue("secret_token", out var t) ? t as string : null, r.ContainsKey("secret_token"))).ToList(), null);
        }
        catch (PostgresException ex)
        {
            _lastPgError = $"{ex.Severity} {ex.SqlState} {ex.MessageText}";
            return DoorAnswer.Refused(door, $"{ex.SqlState} {ex.MessageText}");
        }
        catch (InvalidOperationException ex) when (_pg.State != System.Data.ConnectionState.Open)
        {
            // The server ended the session. Name the last server error and the server's own
            // teardown log, so the failure says why rather than only "Connection is not open".
            throw new InvalidOperationException(
                $"pgwire session lost (state {_pg.FullState}); last server error: {_lastPgError ?? "none"}; " +
                $"server pgwire log:{Environment.NewLine}{_host.LogLines("BifrostQL.Server.Pgwire")}", ex);
        }
    }

    /// <summary>SCAN the players keyspace, then MGET every key it yielded plus the six known keys, pipelined.</summary>
    public async Task<DoorAnswer> RespAsync()
    {
        List<string> scanned;
        try
        {
            scanned = await _resp.ScanAllAsync("players:*");
        }
        catch (RespErrorException ex)
        {
            return DoorAnswer.Refused("resp", "SCAN " + ex.Message);
        }
        var known = GameWorld.Players.Select(p => $"players:{p.Id}").ToArray();
        var replies = await _resp.PipelineAsync(new[] { "MGET" }.Concat(known).ToArray(), new[] { "DBSIZE" });
        if (replies[0] is RespClient.Error e)
            return DoorAnswer.Refused("resp", "MGET " + e.Message);
        var values = (List<object?>)replies[0]!;
        var rows = new List<PlayerRow>();
        for (var i = 0; i < known.Length; i++)
        {
            if (values[i] is not string json)
                continue;
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var has = r.TryGetProperty("secret_token", out var tok);
            rows.Add(new PlayerRow(r.GetProperty("id").GetInt32(), r.GetProperty("handle").GetString()!,
                has && tok.ValueKind == JsonValueKind.String ? tok.GetString() : null, has));
        }
        // SCAN and MGET must agree: the keys SCAN enumerates are exactly the rows MGET can read.
        var scannedIds = scanned.Select(k => int.Parse(k["players:".Length..], CultureInfo.InvariantCulture)).OrderBy(i => i);
        if (!scannedIds.SequenceEqual(rows.Select(r => r.Id).OrderBy(i => i)))
            return new DoorAnswer("resp(SCAN≠MGET)", rows, null);
        return new DoorAnswer("resp", rows, null);
    }

    /// <summary>One MGET of the six known player keys: a single RESP command, so a single request.</summary>
    public async Task<DoorAnswer> RespMGetAsync()
    {
        var known = GameWorld.Players.Select(p => $"players:{p.Id}").ToArray();
        var reply = await _resp.CallAsync(new[] { "MGET" }.Concat(known).ToArray());
        if (reply is RespClient.Error e)
            return DoorAnswer.Refused("resp(mget)", e.Message);
        var rows = new List<PlayerRow>();
        foreach (var value in (List<object?>)reply!)
        {
            if (value is not string json)
                continue;
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var has = r.TryGetProperty("secret_token", out var tok);
            rows.Add(new PlayerRow(r.GetProperty("id").GetInt32(), r.GetProperty("handle").GetString()!,
                has && tok.ValueKind == JsonValueKind.String ? tok.GetString() : null, has));
        }
        return new DoorAnswer("resp(mget)", rows, null);
    }

    public async Task<DoorAnswer> LdapAsync()
    {
        var result = await _ldap.SearchAsync("ou=players," + ChaosHost.LdapBase);
        if (result.ResultCode != 0)
            return DoorAnswer.Refused("ldap", $"resultCode {result.ResultCode} {result.Diagnostic}");
        return new DoorAnswer("ldap", result.Entries.Select(e =>
        {
            var handle = e.Attributes["uid"][0];
            var has = e.Attributes.TryGetValue("description", out var d);
            return new PlayerRow(GameWorld.Players.Single(p => p.Handle == handle).Id, handle, has ? d![0] : null, has);
        }).ToList(), null);
    }

    public async Task<DoorAnswer> GrpcListAsync()
    {
        try
        {
            var rows = await _grpc.Reads.ListAsync("players", GrpcClient.As(Persona), pageSize: 100).WaitAsync(Bounds.Call);
            return new DoorAnswer("grpc(list)", rows.Select(FromGrpc).ToList(), null);
        }
        catch (RpcException ex)
        {
            return DoorAnswer.Refused("grpc(list)", $"{ex.StatusCode} {ex.Status.Detail}");
        }
    }

    public async Task<DoorAnswer> GrpcStreamAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(Bounds.Call);
            var rows = await _grpc.Reads.StreamAsync("players", GrpcClient.As(Persona), cts.Token);
            return new DoorAnswer("grpc(stream)", rows.Select(FromGrpc).ToList(), null);
        }
        catch (RpcException ex)
        {
            return DoorAnswer.Refused("grpc(stream)", $"{ex.StatusCode} {ex.Status.Detail}");
        }
    }

    private static PlayerRow FromGrpc(IReadOnlyDictionary<string, object?> r)
    {
        var has = r.TryGetValue("secret_token", out var t);
        return new PlayerRow(Convert.ToInt32(r["id"], CultureInfo.InvariantCulture), (string)r["handle"]!, has ? t as string : null, has);
    }

    public async Task<DoorAnswer> McpAsync()
    {
        var (result, error) = await Mcp.QueryAsync(_mcp, "players");
        if (error is not null)
            return DoorAnswer.Refused("mcp", error);
        return new DoorAnswer("mcp", result!.Value.GetProperty("rows").EnumerateArray().Select(r =>
        {
            var has = r.TryGetProperty("secret_token", out var tok);
            return new PlayerRow(r.GetProperty("id").GetInt32(), r.GetProperty("handle").GetString()!,
                has && tok.ValueKind == JsonValueKind.String ? tok.GetString() : null, has);
        }).ToList(), null);
    }

    public NpgsqlConnection PgConnection => _pg;
    public RespClient Resp => _resp;
    public GrpcClient Grpc => _grpc;
    public McpClient McpSession => _mcp;
    public BinaryClient Binary => _binary;
    public LdapClient Ldap => _ldap;

    public async ValueTask DisposeAsync()
    {
        await _pg.DisposeAsync();
        await _resp.DisposeAsync();
        await _ldap.DisposeAsync();
        await _binary.DisposeAsync();
        await _mcp.DisposeAsync();
        _grpc.Dispose();
    }
}

/// <summary>What a front door must answer in a given policy state: the C# oracle.</summary>
internal static class Oracle
{
    public sealed record PolicyState(bool TenantFiltered, bool SecretDenied);

    public static readonly PolicyState Open = new(false, false);
    public static readonly PolicyState Tight = new(true, true);

    /// <summary>
    /// Null when <paramref name="answer"/> is exactly right for <paramref name="persona"/> under
    /// <paramref name="state"/>; otherwise why it is not. A refusal is right only where the state
    /// documents one: a door that names the denied column explicitly is refused once it is denied.
    /// </summary>
    public static string? Check(DoorAnswer answer, ChaosHost.Persona persona, PolicyState state)
    {
        var expected = (state.TenantFiltered ? GameWorld.PlayersIn(persona.World) : GameWorld.Players)
            .OrderBy(p => p.Id).ToList();
        var namesSecret = answer.Door is "graphql(wide)" or "binary" or "binary(chunked)" or "pgwire(explicit)";
        if (answer.Rows is null)
        {
            if (state.SecretDenied && namesSecret)
                return null;
            return $"unexpected refusal: {answer}";
        }
        var rows = answer.Rows.OrderBy(r => r.Id).ToList();
        if (!rows.Select(r => r.Id).SequenceEqual(expected.Select(p => p.Id)))
            return $"rows {string.Join(",", rows.Select(r => r.Id))} != expected {string.Join(",", expected.Select(p => p.Id))}: {answer}";
        foreach (var (row, player) in rows.Zip(expected))
        {
            if (row.Handle != player.Handle)
                return $"row {row.Id} handle {row.Handle} != {player.Handle}";
            if (state.SecretDenied && row.Secret is not null)
                return $"LEAK: row {row.Id} secret_token {row.Secret} after it was denied: {answer}";
            if (!state.SecretDenied && answer.Door != "graphql(narrow)" && row.Secret != player.SecretToken)
                return $"row {row.Id} secret {row.Secret ?? "(absent)"} != {player.SecretToken}: {answer}";
        }
        if (state.SecretDenied && namesSecret)
            return $"a query naming the denied column was answered instead of refused: {answer}";
        return null;
    }

    /// <summary>Null when the answer is right under either state (a request that straddled a reload).</summary>
    public static string? CheckEither(DoorAnswer answer, ChaosHost.Persona persona, PolicyState before, PolicyState after)
    {
        var a = Check(answer, persona, before);
        if (a is null) return null;
        var b = Check(answer, persona, after);
        if (b is null) return null;
        if (answer.Refusal is { } r && r.Contains("schema was reloaded", StringComparison.OrdinalIgnoreCase))
            return null;
        return $"neither old ({a}) nor new ({b})";
    }
}
