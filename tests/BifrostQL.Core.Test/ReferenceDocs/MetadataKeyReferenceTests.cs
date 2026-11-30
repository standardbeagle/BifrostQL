using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.ReferenceDocs;

/// <summary>
/// Generates <c>reference/metadata-keys.md</c> from the allow-lists model load enforces
/// (<see cref="MetadataValidator"/>) and the summaries on <see cref="MetadataKeys"/>, and checks
/// the hand-written property tables in <c>reference/configuration.md</c> against the same lists.
/// </summary>
[Trait("Category", ReferenceDocFile.Category)]
public sealed partial class MetadataKeyReferenceTests
{
    private sealed record KeyInfo(string Key, string Area, string? Constant, string? Summary, IReadOnlyList<string> Scopes);

    private static readonly (string Scope, HashSet<string> Keys)[] Scopes =
    {
        ("model", MetadataValidator.KnownDatabaseKeys),
        ("table", MetadataValidator.KnownTableKeys),
        ("column", MetadataValidator.KnownColumnKeys),
    };

    [Fact]
    public void MetadataKeysPage_MatchesTheAllowLists()
    {
        var keys = AllKeys();
        keys.Where(k => string.IsNullOrWhiteSpace(k.Summary)).Select(k => k.Key).Should().BeEmpty(
            "every key model load accepts is described on the consumer page: add a <summary> to its constant");
        var page = ReferenceDocFile.Open("reference/metadata-keys.md");

        var sb = new StringBuilder();
        foreach (var area in keys.GroupBy(k => k.Area).OrderBy(g => g.Key == "Other" ? 1 : 0).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            sb.Append("### ").Append(area.Key).Append("\n\n");
            sb.Append(ReferenceDocFile.Table(
                new[] { "Key", "Applies to", "Description" },
                area.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (IReadOnlyList<string>)new[]
                {
                    $"`{k.Key}`",
                    string.Join(", ", k.Scopes),
                    k.Summary ?? "",
                })));
            sb.Append('\n');
        }
        page.Region("metadata-keys", sb.ToString());

        page.Region("renamed-keys", ReferenceDocFile.Table(
            new[] { "Retired key", "Use instead" },
            RenamedKeys().OrderBy(r => r.Key, StringComparer.Ordinal)
                .Select(r => (IReadOnlyList<string>)new[] { $"`{r.Key}`", $"`{r.Value}`" })));

        page.Region("key-count", $"Model load accepts **{keys.Count}** built-in keys: "
            + $"{Scopes[0].Keys.Count} at model scope, {Scopes[1].Keys.Count} at table scope and {Scopes[2].Keys.Count} at column scope "
            + "(a key can be valid at more than one scope).");
        page.Complete();
    }

    /// <summary>
    /// Every key the hand-written property tables in <c>configuration.md</c> name must be one model
    /// load accepts, at every scope the table's "Applies to" column claims. A doc that names a
    /// retired key, or claims a scope the validator refuses, sends consumers to a startup failure.
    /// </summary>
    [Fact]
    public void ConfigurationPage_PropertyTables_NameOnlyAcceptedKeysAtAcceptedScopes()
    {
        var text = ReferenceDocFile.Open("reference/configuration.md").Text;
        var problems = new List<string>();
        var checkedRows = 0;

        foreach (Match row in PropertyRow().Matches(text))
        {
            var key = row.Groups["key"].Value;
            var appliesTo = row.Groups["scope"].Value;
            var claimed = ScopeWord().Matches(appliesTo).Select(m => m.Value.ToLowerInvariant()).Distinct().ToList();
            if (claimed.Count == 0)
                continue; // not a property row ("Values" / "Description" columns only)

            checkedRows++;
            foreach (var scope in claimed)
            {
                var set = Scopes.Single(s => s.Scope == scope).Keys;
                if (!set.Contains(key))
                    problems.Add($"`{key}` is documented for {scope} scope, but model load refuses it there");
            }
        }

        checkedRows.Should().BeGreaterThan(40, "the property tables were found and parsed");
        problems.Should().BeEmpty();
    }

    private static List<KeyInfo> AllKeys()
    {
        var constants = KeyConstants();
        return Scopes.SelectMany(s => s.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(key =>
            {
                constants.TryGetValue(key, out var field);
                var area = field?.DeclaringType is { } t && t.DeclaringType == typeof(MetadataKeys)
                    ? Humanize(t.Name)
                    : field?.DeclaringType?.DeclaringType is { } outer && outer.DeclaringType == typeof(MetadataKeys)
                        ? Humanize(outer.Name)
                        : field?.DeclaringType is { } config && config.Name.EndsWith("Config", StringComparison.Ordinal)
                            ? Humanize(config.Name[..^"Config".Length])
                            : "Other";
                return new KeyInfo(
                    key,
                    area,
                    field is null ? null : field.DeclaringType!.Name + "." + field.Name,
                    field is null ? null : XmlDocs.Summary(field),
                    Scopes.Where(s => s.Keys.Contains(key)).Select(s => s.Scope).ToList());
            })
            .ToList();
    }

    /// <summary>Key value → the documented constant that names it (MetadataKeys first, then any Core constant).</summary>
    private static Dictionary<string, FieldInfo> KeyConstants()
    {
        static IEnumerable<FieldInfo> Consts(Type t) => t
            .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string));

        static IEnumerable<Type> Nested(Type t) => new[] { t }.Concat(t.GetNestedTypes().SelectMany(Nested));

        var map = new Dictionary<string, FieldInfo>(StringComparer.OrdinalIgnoreCase);
        void Add(FieldInfo f)
        {
            var value = (string)f.GetRawConstantValue()!;
            if (!map.TryGetValue(value, out var existing) || (XmlDocs.Summary(existing) is null && XmlDocs.Summary(f) is not null))
                map[value] = f;
        }

        foreach (var f in Nested(typeof(MetadataKeys)).SelectMany(Consts))
            Add(f);
        foreach (var f in typeof(MetadataValidator).Assembly.GetTypes().Where(t => t.Name.EndsWith("Config", StringComparison.Ordinal)).SelectMany(Consts)
                     .Where(f => f.Name.EndsWith("MetadataKey", StringComparison.Ordinal) && !map.ContainsKey((string)f.GetRawConstantValue()!)))
            Add(f);
        return map;
    }

    private static IReadOnlyDictionary<string, string> RenamedKeys() =>
        (IReadOnlyDictionary<string, string>)typeof(MetadataValidator).Assembly
            .GetType("BifrostQL.Core.Model.ModelConfigValidator", throwOnError: true)!
            .GetField("RenamedMetadataKeys", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    /// <summary><c>FileStorage</c> → <c>File storage</c>; <c>Ui</c> → <c>UI</c>.</summary>
    private static string Humanize(string name) => name switch
    {
        "Ui" => "UI",
        "Eav" => "EAV",
        "Cdc" => "CDC (outbound events)",
        "Fts" => "Full-text search",
        "Grpc" => "gRPC",
        "Ldap" => "LDAP",
        "RawSql" => "Raw SQL",
        _ => CapitalRun().Replace(name, m => " " + m.Value.ToLowerInvariant()).Trim() is var s && s.Length > 0
            ? char.ToUpperInvariant(s[0]) + s[1..]
            : name,
    };

    // A configuration.md property row: | `key` | values | applies-to | description |
    [GeneratedRegex(@"^\|\s*`(?<key>[a-z][a-z0-9-]*)`\s*\|(?:\\\||[^|\n])*\|(?<scope>(?:\\\||[^|\n])*)\|", RegexOptions.Multiline)]
    private static partial Regex PropertyRow();

    [GeneratedRegex(@"\b(model|table|column)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ScopeWord();

    [GeneratedRegex(@"(?<!^)[A-Z]")]
    private static partial Regex CapitalRun();
}
