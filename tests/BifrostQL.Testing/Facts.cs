using System.Collections;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Xunit.Sdk;

namespace BifrostQL.Testing;

/// <summary>The test itself is wrong: its set-up, what it reads, or its expectation. Never the product's failure.</summary>
public sealed class TestFaultException(string message) : Exception("FAULT IN THE TEST: " + message);

/// <summary>
/// What a test observed, as named values, judged in one place. The test performs a step and adds
/// what it reads; <see cref="Verify"/> compares all of it with an expectation written one fact a line:
/// <code>
/// reply = +OK
/// users(1).name = "alice2"
/// error ~ unknown column
/// </code>
/// <c>=</c> is the whole value, <c>~</c> a part of it. Every difference is reported at once, and a fact
/// the expectation does not name is one of them: what is not checked is not passed.
/// </summary>
public sealed class Facts
{
    private static readonly JsonSerializerOptions Quoted = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Dictionary<string, string> _observed = new(StringComparer.Ordinal);

    /// <summary>Adds a value; its type shows (<c>1</c>, <c>1L</c>, <c>"1"</c>), so that types are compared too.</summary>
    public void Add(string path, object? value) => AddText(path, Show(value));

    /// <summary>Adds text the test composed itself, without quotes.</summary>
    public void AddText(string path, string text)
    {
        if (path.Length == 0 || path.Any(char.IsWhiteSpace) || text.Length == 0 || text != text.Trim() || text.Contains('\n'))
            throw new TestFaultException($"'{path}' cannot be written as one line of an expectation.");
        if (!_observed.TryAdd(path, text))
            throw new TestFaultException($"'{path}' was observed twice.");
    }

    /// <summary>Adds what differs between two readings of the same rows. Rows that stayed as they were add nothing.</summary>
    public void AddChanges(IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> before,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> after)
    {
        foreach (var (key, row) in before)
        {
            if (!after.TryGetValue(key, out var now))
            {
                AddText(key, "gone");
                continue;
            }
            foreach (var column in row.Keys.Union(now.Keys))
            {
                var value = now.TryGetValue(column, out var v) ? Show(v) : "gone";
                if (!row.TryGetValue(column, out var old) || Show(old) != value)
                    AddText($"{key}.{column}", value);
            }
        }
        foreach (var (key, row) in after.Where(r => !before.ContainsKey(r.Key)))
            AddText(key, "new " + Show(row));
    }

    public void Verify(string expected)
    {
        var differences = new List<string>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in expected.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', 3);
            if (parts is not [var path, "=" or "~", { Length: > 0 } value])
                throw new TestFaultException($"'{line}' is not 'path = value' or 'path ~ part'.");
            if (!named.Add(path))
                throw new TestFaultException($"the expectation names '{path}' twice.");
            if (!_observed.TryGetValue(path, out var observed))
                differences.Add($"{path}: expected {value}, observed nothing");
            else if (parts[1] == "=" ? observed != value : !observed.Contains(value, StringComparison.Ordinal))
                differences.Add($"{path}: expected {(parts[1] == "~" ? "a part " : "")}{value}, observed {observed}");
        }
        if (named.Count == 0)
            throw new TestFaultException("the expectation compares nothing.");
        differences.AddRange(_observed.Where(f => !named.Contains(f.Key)).Select(f => $"{f.Key}: not expected, observed {f.Value}"));
        if (differences.Count > 0)
            throw new XunitException(string.Join("\n  ", differences.Prepend($"{differences.Count} difference(s):")));
    }

    /// <summary>One value as an expectation writes it. A type without a form of its own is a fault, not a guess.</summary>
    public static string Show(object? value) => value switch
    {
        null => "null",
        string s => JsonSerializer.Serialize(s, Quoted),
        bool b => b ? "true" : "false",
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture) + "L",
        decimal m => m.ToString(CultureInfo.InvariantCulture) + "m",
        double d => d.ToString("R", CultureInfo.InvariantCulture) + "d",
        DateTime t => t.ToString("O", CultureInfo.InvariantCulture) + (t.Kind == DateTimeKind.Unspecified ? " unspecified" : ""),
        DateTimeOffset t => "offset " + t.ToString("O", CultureInfo.InvariantCulture),
        Guid g => "guid " + g,
        Enum e => e.ToString(),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        IEnumerable<KeyValuePair<string, object?>> map =>
            "{" + string.Join(", ", map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {Show(p.Value)}")) + "}",
        IEnumerable list => "[" + string.Join(", ", list.Cast<object?>().Select(Show)) + "]",
        _ => throw new TestFaultException($"a {value.GetType().Name} has no written form; add the values it is made of."),
    };
}
