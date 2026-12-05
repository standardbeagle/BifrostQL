using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// The museum's single notion of "the same value": every front door's wire form and the oracle's
/// ADO value reduce to one canonical string per <see cref="Kind"/>. Canonical forms are lossless:
/// integers as exact decimal text, decimals by exact value, floats by their round-trip bits (so
/// negative zero, NaN and the infinities stay distinct), timestamps as full 100 ns ticks, bytes as
/// hex. Parsing is invariant-culture and exact; anything that does not parse canonicalises to a
/// tagged form (<c>!unparsed:</c>) so it can never equal a real value.
/// </summary>
public static class Canon
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ---- canonical renderers -------------------------------------------------------------------

    public static string Int(BigInteger v) => v.ToString(Inv);
    public static string Dec(decimal v) => v == 0 ? "0" : TrimDec(v.ToString(Inv));
    public static string Dbl(double v) => double.IsNegative(v) && v == 0 ? "-0" : v.ToString("R", Inv);
    public static string Sgl(float v) => float.IsNegative(v) && v == 0 ? "-0" : v.ToString("R", Inv);
    public static string Hex(byte[] v) => "0x" + Convert.ToHexString(v);
    public static string Date(DateOnly v) => v.ToString("yyyy-MM-dd", Inv);
    public static string Time(TimeSpan v) => v.ToString("c", Inv);
    public static string Dt(DateTime v) => v.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", Inv);
    public static string Dto(DateTimeOffset v) => v.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", Inv) + "Z";
    public static string Uuid(Guid v) => v.ToString("D");

    private static string TrimDec(string text)
    {
        if (!text.Contains('.')) return text;
        text = text.TrimEnd('0');
        return text.EndsWith('.') ? text[..^1] : text;
    }

    public static string Json(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            return Render(node);
        }
        catch (JsonException)
        {
            return "!unparsed-json:" + text;
        }
    }

    private static string Render(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject obj => "{" + string.Join(",", obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Render(p.Value))) + "}",
        JsonArray arr => "[" + string.Join(",", arr.Select(Render)) + "]",
        JsonValue value when value.GetValueKind() == JsonValueKind.Number => NumberText(value.ToJsonString()),
        _ => node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
    };

    private static string NumberText(string raw) =>
        decimal.TryParse(raw, NumberStyles.Float, Inv, out var d) ? Dec(d) : raw;

    // ---- from a CLR value (oracle ADO readers, the expected seed values, decoded gRPC fields) ----

    public static string? FromClr(object? value, Kind kind)
    {
        if (value is null or DBNull) return null;
        try
        {
            return kind switch
            {
                Kind.Int => value switch
                {
                    string s => FromText(s, kind),
                    bool b => b ? "1" : "0",
                    _ => Int(value switch
                    {
                        ulong u => new BigInteger(u),
                        decimal m => new BigInteger(m),
                        double d => new BigInteger(d),
                        _ => new BigInteger(Convert.ToInt64(value, Inv)),
                    }),
                },
                Kind.Decimal => value switch
                {
                    string s => FromText(s, kind),
                    double d => "!double:" + Dbl(d),
                    float f => "!single:" + Sgl(f),
                    _ => Dec(Convert.ToDecimal(value, Inv)),
                },
                Kind.Double => value switch
                {
                    string s => FromText(s, kind),
                    _ => Dbl(Convert.ToDouble(value, Inv)),
                },
                Kind.Single => value switch
                {
                    string s => FromText(s, kind),
                    double d => ((double)(float)d).Equals(d) || double.IsNaN(d) ? Sgl((float)d) : "!double:" + Dbl(d),
                    _ => Sgl(Convert.ToSingle(value, Inv)),
                },
                Kind.Bool => value switch
                {
                    bool b => b ? "true" : "false",
                    string s => FromText(s, kind),
                    ulong u => u == 0 ? "false" : u == 1 ? "true" : "!int:" + u,
                    _ => Convert.ToInt64(value, Inv) switch { 0 => "false", 1 => "true", var n => "!int:" + n },
                },
                Kind.Text or Kind.Opaque => value switch
                {
                    string s => FromText(s, kind),
                    char[] cs => new string(cs),
                    _ => "!" + value.GetType().Name + ":" + Convert.ToString(value, Inv),
                },
                Kind.Bytes => value switch
                {
                    byte[] b => Hex(b),
                    string s => FromText(s, kind),
                    _ => "!" + value.GetType().Name,
                },
                Kind.Date => value switch
                {
                    DateOnly d => Date(d),
                    DateTime dt => dt.TimeOfDay == TimeSpan.Zero ? Date(DateOnly.FromDateTime(dt)) : "!datetime:" + Dt(dt),
                    DateTimeOffset dto => dto.TimeOfDay == TimeSpan.Zero && dto.Offset == TimeSpan.Zero ? Date(DateOnly.FromDateTime(dto.DateTime)) : "!dto:" + Dto(dto),
                    string s => FromText(s, kind),
                    _ => "!" + value.GetType().Name,
                },
                Kind.Time => value switch
                {
                    TimeSpan t => Time(t),
                    TimeOnly t => Time(t.ToTimeSpan()),
                    string s => FromText(s, kind),
                    _ => "!" + value.GetType().Name,
                },
                Kind.DateTime => value switch
                {
                    DateTime dt => Dt(dt),
                    DateTimeOffset dto => dto.Offset == TimeSpan.Zero ? Dt(dto.DateTime) : "!shifted:" + Dto(dto),
                    string s => FromText(s, kind),
                    _ => "!" + value.GetType().Name,
                },
                Kind.DateTimeOffset => value switch
                {
                    DateTimeOffset dto => Dto(dto),
                    DateTime { Kind: DateTimeKind.Utc } dt => Dto(new DateTimeOffset(dt)),
                    DateTime dt => "!naive:" + Dt(dt),
                    string s => FromText(s, kind),
                    _ => "!" + value.GetType().Name,
                },
                Kind.Guid => value switch
                {
                    Guid g => Uuid(g),
                    string s => FromText(s, kind),
                    _ => "!" + value.GetType().Name,
                },
                Kind.Json => value switch
                {
                    string s => Json(s),
                    // SQLite hands back a bare JSON scalar ("0") as its integer or real.
                    long or double => Json(Convert.ToString(value, Inv)!),
                    _ => "!" + value.GetType().Name,
                },
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            return $"!unconvertible:{value.GetType().Name}:{value}";
        }
    }

    // ---- from wire text (pgwire text format, RESP bulk strings) ---------------------------------

    public static string? FromText(string? text, Kind kind)
    {
        if (text is null) return null;
        switch (kind)
        {
            case Kind.Int:
                return BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, Inv, out var bi) ? Int(bi) : "!unparsed:" + text;
            case Kind.Decimal:
                return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, Inv, out var m) ? Dec(m) : "!unparsed:" + text;
            case Kind.Double:
                return ParseDouble(text, out var d) ? Dbl(d) : "!unparsed:" + text;
            case Kind.Single:
                return float.TryParse(Normalise(text), NumberStyles.Float, Inv, out var f) ? Sgl(f) : "!unparsed:" + text;
            case Kind.Bool:
                return text switch { "t" or "true" or "True" or "1" => "true", "f" or "false" or "False" or "0" => "false", _ => "!unparsed:" + text };
            case Kind.Text:
                return text;
            case Kind.Opaque:
                // SQL Server re-serializes xml on read (<a/> as <a />); both spell one document.
                return text.Replace(" />", "/>", StringComparison.Ordinal);
            case Kind.Bytes:
                if (text.StartsWith("\\x", StringComparison.Ordinal))
                    return TryHex(text[2..]) is { } hb ? Hex(hb) : "!unparsed:" + text;
                return TryBase64(text) is { } b64 ? Hex(b64) : "!unparsed:" + text;
            case Kind.Date:
                if (DateOnly.TryParseExact(text, "yyyy-MM-dd", Inv, DateTimeStyles.None, out var date)) return Date(date);
                return ParseDateTime(text, out var dateTime, out var off) && dateTime.TimeOfDay == TimeSpan.Zero && (off ?? TimeSpan.Zero) == TimeSpan.Zero
                    ? Date(DateOnly.FromDateTime(dateTime)) : "!unparsed:" + text;
            case Kind.Time:
                return TimeSpan.TryParseExact(text, ["c", @"hh\:mm\:ss", @"hh\:mm\:ss\.FFFFFFF"], Inv, out var t) ? Time(t) : "!unparsed:" + text;
            case Kind.DateTime:
                if (!ParseDateTime(text, out var naive, out var offset)) return "!unparsed:" + text;
                return offset is null || offset == TimeSpan.Zero ? Dt(naive) : "!shifted:" + text;
            case Kind.DateTimeOffset:
                if (!ParseDateTime(text, out var local, out var zone)) return "!unparsed:" + text;
                return zone is null ? "!naive:" + text : Dto(new DateTimeOffset(local, zone.Value));
            case Kind.Guid:
                return Guid.TryParseExact(text, "D", out var g) ? Uuid(g) : "!unparsed:" + text;
            case Kind.Json:
                return Json(text);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static string Normalise(string text) => text switch
    {
        // Every JSON door spells the specials "NaN", "Infinity" and "-Infinity" (WireJson), as
        // PostgreSQL's text does; any other spelling (OData's INF, RESP's inf) is a mismatch.
        "Infinity" => "Infinity",
        "-Infinity" => "-Infinity",
        "NaN" => "NaN",
        _ when text.Contains("inf", StringComparison.OrdinalIgnoreCase) || text.Contains("nan", StringComparison.OrdinalIgnoreCase) => "!" + text,
        _ => text,
    };

    private static bool ParseDouble(string text, out double value) =>
        double.TryParse(Normalise(text), NumberStyles.Float, Inv, out value);

    /// <summary>ISO-8601 with 'T' or a space, up to 7 fraction digits, an optional Z / ±hh / ±hh:mm.</summary>
    private static bool ParseDateTime(string text, out DateTime value, out TimeSpan? offset)
    {
        offset = null;
        var body = text.Replace(' ', 'T');
        if (body.EndsWith('Z'))
        {
            offset = TimeSpan.Zero;
            body = body[..^1];
        }
        else
        {
            var tIndex = body.IndexOf('T');
            var signIndex = tIndex < 0 ? -1 : body.LastIndexOfAny(['+', '-']);
            if (signIndex > tIndex && tIndex > 0)
            {
                var zone = body[signIndex..];
                body = body[..signIndex];
                var sign = zone[0] == '-' ? -1 : 1;
                var parts = zone[1..].Split(':');
                if (!int.TryParse(parts[0], NumberStyles.None, Inv, out var hh)) { value = default; return false; }
                var mm = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, Inv, out var parsedMm) ? parsedMm : 0;
                offset = TimeSpan.FromMinutes(sign * (hh * 60 + mm));
            }
        }
        return DateTime.TryParseExact(body, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm"], Inv, DateTimeStyles.None, out value);
    }

    private static byte[]? TryHex(string hex)
    {
        try { return Convert.FromHexString(hex); } catch (FormatException) { return null; }
    }

    private static byte[]? TryBase64(string text)
    {
        try { return Convert.FromBase64String(text); } catch (FormatException) { return null; }
    }

    // ---- from JSON (GraphQL, WS, OData, MCP, RESP GET) ----------------------------------------

    public static string? FromJson(JsonElement element, Kind kind)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.True:
                return kind == Kind.Bool ? "true" : "!json-bool:true";
            case JsonValueKind.False:
                return kind == Kind.Bool ? "false" : "!json-bool:false";
            case JsonValueKind.Number:
                return kind switch
                {
                    Kind.Int or Kind.Decimal or Kind.Double or Kind.Single => FromText(element.GetRawText(), kind),
                    Kind.Json => Json(element.GetRawText()),
                    Kind.Bool => "!json-number:" + element.GetRawText(),
                    _ => "!json-number:" + element.GetRawText(),
                };
            case JsonValueKind.String:
                var text = element.GetString()!;
                return kind switch
                {
                    Kind.Bool => "!json-string:" + text,
                    Kind.Bytes => TryBase64(text) is { } b ? Hex(b) : "!unparsed-base64:" + text,
                    _ => FromText(text, kind),
                };
            default:
                return kind == Kind.Json ? Json(element.GetRawText()) : "!json-" + element.ValueKind + ":" + element.GetRawText();
        }
    }

    /// <summary>A short, printable rendering of a canonical value for failure messages.</summary>
    public static string Show(string? canonical)
    {
        if (canonical is null) return "NULL";
        var escaped = new StringBuilder();
        foreach (var rune in canonical.EnumerateRunes())
        {
            if (escaped.Length > 120) { escaped.Append($"…(len {canonical.Length})"); break; }
            escaped.Append(rune.Value is < 0x20 or > 0x7E ? $"\\u{{{rune.Value:X}}}" : rune.ToString());
        }
        return escaped.ToString();
    }
}
