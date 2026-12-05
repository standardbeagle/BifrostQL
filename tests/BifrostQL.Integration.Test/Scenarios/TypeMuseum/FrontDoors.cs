using System.Globalization;
using System.Text;
using System.Text.Json;
using BifrostQL.Server.Grpc;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>A front door's reading of a table: (row key, column) → canonical value.</summary>
public sealed class Reading : Dictionary<(string Row, string Column), string?>
{
    public string Door { get; }
    public Reading(string door) => Door = door;
}

/// <summary>
/// Reads the museum through each front door and reduces what came back to canonical values. Row
/// identity is the canonical text of the row's key, so different doors index the same rows the
/// same way whatever spelling they use for the key.
/// </summary>
public sealed class FrontDoors(MuseumEngine engine, MuseumHost host, MuseumGraphQl graphQl)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public IReadOnlyList<(string Name, Kind Kind)> ArtifactColumns =>
        engine.Columns.Select(c => (c.Name, c.Kind)).Prepend(("id", Kind.Int)).ToList();

    // ---- the oracle --------------------------------------------------------------------------

    public async Task<Reading> OracleAsync<T>(MuseumFixture<T> fixture, string table, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys)
        where T : MuseumEngine, new()
    {
        var select = string.Join(", ", columns.Select(c => OracleExpr(c.Name, c.Kind)));
        var rows = await fixture.QueryAsync($"SELECT {select} FROM {engine.Q(table)}");
        var reading = new Reading("oracle");
        foreach (var row in rows)
        {
            var values = columns.Select((c, i) => Canon.FromClr(OracleValue(row[i], c.Kind), c.Kind)).ToArray();
            var rowKey = RowKey(keys.Select(k => values[columns.ToList().FindIndex(c => c.Name == k)]));
            for (var i = 0; i < columns.Count; i++)
                reading[(rowKey, columns[i].Name)] = values[i];
        }
        return reading;
    }

    private string OracleExpr(string column, Kind kind) => (engine, kind) switch
    {
        // citext is an extension type Npgsql cannot read by OID; text is its value.
        // Dates and timestamps too: Npgsql reads a stored -infinity back as DateTime.MinValue,
        // which would let a year-0001 value that was stored as -infinity pass.
        // Text through the type's output function (format), not ::text: a char(n) cast to text
        // drops its padding, which every door (and the wire) keeps.
        (PostgresMuseum, Kind.Opaque or Kind.Text) => $"CASE WHEN {engine.Q(column)} IS NULL THEN NULL ELSE format('%s', {engine.Q(column)}) END",
        (PostgresMuseum, Kind.Date or Kind.DateTime) => $"{engine.Q(column)}::text",
        (SqlServerMuseum, Kind.Opaque) => $"CAST({engine.Q(column)} AS NVARCHAR(MAX))",
        // MySQL's text protocol prints a FLOAT to six significant digits; widened to DOUBLE it
        // carries the stored single exactly, and Canon narrows it back. Multiplied, not added:
        // -0 + 0e0 is +0, which hid a stored negative zero.
        (MySqlMuseum, Kind.Single) => $"({engine.Q(column)} * 1e0)",
        _ => engine.Q(column),
    };

    private object? OracleValue(object? value, Kind kind) => (engine, kind, value) switch
    {
        (SqliteMuseum, Kind.Guid, byte[] { Length: 16 } b) => new Guid(b),
        (SqliteMuseum, Kind.Bool, long l) => l != 0,
        // A REAL read as a decimal keeps 15 significant digits on every TFM. The explicit cast
        // did so up to .NET 10; .NET 11 converts the exact binary value, so 0.0001 read as
        // 0.0001000000000000000047921736 there.
        (SqliteMuseum, Kind.Decimal, double d) => decimal.Parse(d.ToString("G15", Inv), NumberStyles.Float, Inv),
        (SqliteMuseum, Kind.Decimal, long l) => (decimal)l,
        (MySqlMuseum, Kind.Bool, sbyte s) => s != 0,
        (MySqlMuseum, Kind.Bool, ulong u) => u != 0,
        _ => value,
    };

    public static string RowKey(IEnumerable<string?> parts) => string.Join("|", parts.Select(p => p ?? "NULL"));

    // ---- GraphQL over HTTP and the binary WebSocket share one document ----------------------

    public string SelectAllDocument(string table, IEnumerable<string> columns) =>
        $"{{ {table}(limit: 1000) {{ data {{ {string.Join(" ", columns)} }} }} }}";

    public Reading FromGraphQlData(string door, JsonElement data, string table, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys)
    {
        var reading = new Reading(door);
        foreach (var row in data.GetProperty(table).GetProperty("data").EnumerateArray())
            AddJsonRow(reading, row, columns, keys);
        return reading;
    }

    public static void AddJsonRow(Reading reading, JsonElement row, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys)
    {
        var values = columns.ToDictionary(c => c.Name, c => row.TryGetProperty(c.Name, out var v) ? Canon.FromJson(v, c.Kind) : "!absent");
        var rowKey = RowKey(keys.Select(k => values[k]));
        foreach (var (name, value) in values)
            reading[(rowKey, name)] = value;
    }

    /// <summary>
    /// Reads through GraphQL, keeping a field error as that cell's value (<c>!error:CODE</c>) so one
    /// unreadable column shows up as a mismatch on exactly its cells instead of hiding the rest.
    /// </summary>
    public async Task<Reading> GraphQlAsync(string table, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys)
    {
        var reply = await graphQl.PostAsync(SelectAllDocument(table, columns.Select(c => c.Name)));
        if (!reply.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty(table, out var root) || root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"GraphQL read of {table} returned no data: {reply}");
        var reading = FromGraphQlData("graphql", data, table, columns, keys);
        if (!reply.TryGetProperty("errors", out var errors))
            return reading;
        var rows = root.GetProperty("data").EnumerateArray().ToList();
        foreach (var error in errors.EnumerateArray())
        {
            if (!error.TryGetProperty("path", out var path) || path.GetArrayLength() != 4)
                throw new InvalidOperationException($"GraphQL read of {table} failed: {error}");
            var row = rows[path[2].GetInt32()];
            var rowKey = RowKey(keys.Select(k => Canon.FromJson(row.GetProperty(k), columns.Single(c => c.Name == k).Kind)));
            var code = error.TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var c) ? c.GetString() : "?";
            reading[(rowKey, path[3].GetString()!)] = $"!error:{code}";
        }
        return reading;
    }

    public async Task<Reading> WebSocketAsync(string table, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys)
        => FromGraphQlData("binary-ws", await MuseumWs.QueryAsync(host, SelectAllDocument(table, columns.Select(c => c.Name))), table, columns, keys);

    // ---- OData ------------------------------------------------------------------------------

    public async Task<Reading> ODataAsync(string table, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys, string query = "")
    {
        var body = await graphQl.GetAsync($"/odata/{table}{(query.Length > 0 ? "?" + query : "")}");
        using var doc = JsonDocument.Parse(body);
        var reading = new Reading("odata");
        foreach (var row in doc.RootElement.GetProperty("value").EnumerateArray())
            AddJsonRow(reading, row, columns, keys);
        return reading;
    }

    // ---- MCP --------------------------------------------------------------------------------

    public async Task<Reading> McpAsync(MuseumMcp mcp, string table, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys, object? filter = null)
    {
        var result = await mcp.QueryAsync(table, filter);
        var reading = new Reading("mcp");
        foreach (var row in result.GetProperty("rows").EnumerateArray())
            AddJsonRow(reading, row, columns, keys);
        return reading;
    }

    // ---- RESP -------------------------------------------------------------------------------

    /// <summary>The RESP key for a row: table, then each key part in its canonical RESP spelling.</summary>
    public static string RespKey(string table, IEnumerable<(object? Value, Kind Kind)> parts) =>
        table + ":" + string.Join(":", parts.Select(p => RespSegment(p.Value, p.Kind)));

    public static string RespSegment(object? value, Kind kind) => value switch
    {
        DateTime dt => dt.ToString("yyyyMMdd'T'HHmmss", Inv) + Fraction(dt.Ticks),
        DateTimeOffset dto => dto.UtcDateTime.ToString("yyyyMMdd'T'HHmmss", Inv) + Fraction(dto.UtcTicks) + "Z",
        DateOnly d => d.ToString("yyyyMMdd", Inv) + "T000000",
        Guid g => g.ToString("D"),
        byte[] b => Convert.ToBase64String(b),
        IFormattable f => f.ToString(null, Inv),
        _ => Convert.ToString(value, Inv) ?? "",
    };

    private static string Fraction(long ticks)
    {
        var frac = ticks % TimeSpan.TicksPerSecond;
        return frac == 0 ? "" : "." + frac.ToString("0000000", Inv).TrimEnd('0');
    }

    public static void AddRespJson(Reading reading, string? json, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys, string expectedRowKey)
    {
        if (json is null)
        {
            reading[(expectedRowKey, "!row")] = "!missing";
            return;
        }
        using var doc = JsonDocument.Parse(json);
        AddJsonRow(reading, doc.RootElement, columns, keys);
    }

    // ---- pgwire -----------------------------------------------------------------------------

    public async Task<Reading> PgTextAsync(string table, IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys)
    {
        var sql = $"SELECT {string.Join(", ", columns.Select(c => c.Name))} FROM {table}";
        var rows = await MuseumPg.QueryAsync(host, sql, text: true);
        var reading = new Reading("pgwire-text");
        foreach (var row in rows)
        {
            var values = columns.ToDictionary(c => c.Name, c => row.TryGetValue(c.Name, out var v) ? Canon.FromText((string?)v, c.Kind) : "!absent");
            var rowKey = RowKey(keys.Select(k => values[k]));
            foreach (var (name, value) in values) reading[(rowKey, name)] = value;
        }
        return reading;
    }

    // ---- gRPC -------------------------------------------------------------------------------

    public static Reading FromGrpcRows(string door, GrpcMessage rowMessage, IEnumerable<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<(string Name, Kind Kind)> columns, IReadOnlyList<string> keys)
    {
        var reading = new Reading(door);
        var fields = rowMessage.Fields.ToDictionary(f => f.Name);
        foreach (var row in rows)
        {
            var values = columns.ToDictionary(c => c.Name, c =>
            {
                if (!fields.TryGetValue(c.Name, out var field)) return "!no-field";
                if (!row.TryGetValue(c.Name, out var v)) return field.Optional ? null : GrpcDefault(field.Scalar, c.Kind);
                return GrpcCanon(v, field.Scalar, c.Kind);
            });
            var rowKey = RowKey(keys.Select(k => values[k]));
            foreach (var (name, value) in values) reading[(rowKey, name)] = value;
        }
        return reading;
    }

    private static string? GrpcDefault(GrpcScalarKind? scalar, Kind kind) => scalar switch
    {
        GrpcScalarKind.Int32 or GrpcScalarKind.Int64 or GrpcScalarKind.UInt64 => Canon.FromClr(0L, kind),
        GrpcScalarKind.Bool => Canon.FromClr(false, kind),
        GrpcScalarKind.Double => Canon.FromClr(0d, kind),
        GrpcScalarKind.Float => Canon.FromClr(0f, kind),
        GrpcScalarKind.Bytes => kind == Kind.Bytes ? Canon.Hex([]) : "!bytes-default",
        GrpcScalarKind.String => Canon.FromText("", kind),
        _ => "!default",
    };

    private static string? GrpcCanon(object? value, GrpcScalarKind? scalar, Kind kind)
    {
        if (value is null) return null;
        if (scalar == GrpcScalarKind.Bytes && kind != Kind.Bytes)
            return "!bytes:" + Convert.ToHexString((byte[])value);
        if (scalar == GrpcScalarKind.String && kind == Kind.Bytes)
            return Canon.FromText((string)value, kind);
        if (scalar == GrpcScalarKind.Timestamp && value is DateTime utc)
            return kind switch
            {
                Kind.DateTimeOffset => Canon.Dto(new DateTimeOffset(utc)),
                Kind.DateTime => Canon.Dt(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)),
                Kind.Date => utc.TimeOfDay == TimeSpan.Zero ? Canon.Date(DateOnly.FromDateTime(utc)) : "!ts:" + Canon.Dt(utc),
                _ => "!ts:" + Canon.Dt(utc),
            };
        return value is string s ? Canon.FromText(s, kind) : Canon.FromClr(value, kind);
    }

    // ---- diffing ----------------------------------------------------------------------------

    /// <summary>Every cell where <paramref name="door"/> disagrees with <paramref name="oracle"/>, minus the known ones.</summary>
    public static List<string> Diff(Reading oracle, Reading door, ISet<(string Row, string Column)>? excluded = null)
    {
        var problems = new List<string>();
        foreach (var ((row, column), expected) in oracle)
        {
            if (excluded?.Contains((row, column)) == true || excluded?.Contains(("*", column)) == true) continue;
            if (!door.TryGetValue((row, column), out var actual))
            {
                problems.Add($"{door.Door} row {Canon.Show(row)} {column}: missing (expected {Canon.Show(expected)})");
                continue;
            }
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
                problems.Add($"{door.Door} row {Canon.Show(row)} {column}: expected {Canon.Show(expected)} got {Canon.Show(actual)}");
        }
        foreach (var key in door.Keys.Where(k => !oracle.ContainsKey(k) && excluded?.Contains(k) != true && excluded?.Contains(("*", k.Column)) != true))
            problems.Add($"{door.Door} row {Canon.Show(key.Row)} {key.Column}: unexpected {Canon.Show(door[key])}");
        return problems;
    }

    public static string Report(IEnumerable<string> problems)
    {
        var list = problems.ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"{list.Count} mismatch(es):");
        foreach (var p in list.Take(200)) sb.AppendLine("  " + p);
        return sb.ToString();
    }
}
