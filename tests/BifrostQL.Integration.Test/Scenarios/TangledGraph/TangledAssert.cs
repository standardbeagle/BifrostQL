using System.Text.Json;
using System.Text.Json.Nodes;

namespace BifrostQL.Integration.Test.Scenarios.TangledGraph;

/// <summary>Structural JSON comparison: objects ignore property order, arrays keep it.</summary>
public static class TangledAssert
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void Json(object? expected, JsonElement actual, string because)
    {
        var e = JsonSerializer.SerializeToNode(expected, Options);
        var a = JsonNode.Parse(actual.GetRawText());
        if (JsonNode.DeepEquals(e, a))
            return;
        throw new Xunit.Sdk.XunitException(
            $"{because}\nfirst difference: {FirstDifference(e, a, "$")}\n--- expected ---\n{Truncate(e?.ToJsonString(Options))}\n--- actual ---\n{Truncate(a?.ToJsonString(Options))}");
    }

    private static string FirstDifference(JsonNode? e, JsonNode? a, string path)
    {
        if (e is JsonObject eo && a is JsonObject ao)
        {
            foreach (var (k, v) in eo)
            {
                if (!ao.ContainsKey(k)) return $"{path}.{k} missing in actual";
                if (!JsonNode.DeepEquals(v, ao[k])) return FirstDifference(v, ao[k], $"{path}.{k}");
            }
            foreach (var (k, _) in ao)
                if (!eo.ContainsKey(k)) return $"{path}.{k} unexpected in actual";
        }
        if (e is JsonArray ea && a is JsonArray aa)
        {
            for (var i = 0; i < Math.Min(ea.Count, aa.Count); i++)
                if (!JsonNode.DeepEquals(ea[i], aa[i])) return FirstDifference(ea[i], aa[i], $"{path}[{i}]");
            if (ea.Count != aa.Count) return $"{path} length expected {ea.Count} actual {aa.Count}";
        }
        return $"{path}: expected {Truncate(e?.ToJsonString(Options), 400)} actual {Truncate(a?.ToJsonString(Options), 400)}";
    }

    public static List<int> Ids(JsonElement paged, string key = "id")
        => paged.GetProperty("data").EnumerateArray().Select(r => r.GetProperty(key).GetInt32()).ToList();

    private static string? Truncate(string? s, int max = 6000) => s is not null && s.Length > max ? s[..max] + "…(truncated)" : s;
}
