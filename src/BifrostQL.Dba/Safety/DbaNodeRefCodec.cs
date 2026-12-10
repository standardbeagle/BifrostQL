using System.Globalization;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;

namespace BifrostQL.Dba.Safety;

/// <summary>
/// A parsed node-ref id: its engine and its tagged segments, in order. Numeric segments are
/// catalog ids (SQL Server database_id/object_id/index_id/partition_number, Postgres oids);
/// name segments (MySQL, SQLite) are names the server issued. Every use re-resolves them
/// against the catalog with parameters; nothing here is ever put into SQL text.
/// </summary>
public sealed class DbaNodeId
{
    private readonly List<(char Tag, string Value)> _segments;

    internal DbaNodeId(BifrostDbProvider engine, List<(char Tag, string Value)> segments)
    {
        Engine = engine;
        _segments = segments;
    }

    public BifrostDbProvider Engine { get; }

    public IReadOnlyList<(char Tag, string Value)> Segments => _segments;

    public bool Has(char tag) => _segments.Any(s => s.Tag == tag);

    /// <summary>The numeric segment <paramref name="tag"/>; throws the client-caused refusal when absent.</summary>
    public long Number(char tag) =>
        TryNumber(tag, out var n) ? n : throw DbaNodeRefCodec.Invalid();

    public bool TryNumber(char tag, out long value)
    {
        foreach (var (t, v) in _segments)
        {
            if (t == tag)
            {
                value = long.Parse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                return true;
            }
        }
        value = 0;
        return false;
    }

    /// <summary>The name segment <paramref name="tag"/>; throws the client-caused refusal when absent.</summary>
    public string Name(char tag) =>
        TryName(tag, out var n) ? n : throw DbaNodeRefCodec.Invalid();

    public bool TryName(char tag, out string value)
    {
        foreach (var (t, v) in _segments)
        {
            if (t == tag)
            {
                value = v;
                return true;
            }
        }
        value = "";
        return false;
    }

    public override string ToString() => DbaNodeRefCodec.Format(Engine, _segments);
}

/// <summary>
/// Builds and strictly parses node-ref ids (spec 3.3):
/// <c>&lt;engine&gt;(:&lt;tag&gt;&lt;value&gt;)*</c>, where engine is <c>mssql</c>, <c>pg</c>,
/// <c>mysql</c> or <c>sqlite</c>, each engine has a fixed tag alphabet, numeric tags take an
/// invariant integer (<c>-?[0-9]{1,10}</c>) and name tags take base64url (no padding). Zero
/// segments name the server/root. A tag may appear once. Anything else, an id over
/// <see cref="MaxIdLength"/>, a name over <see cref="MaxNameLength"/> or another engine's prefix is
/// refused with one message that carries no part of the id.
/// </summary>
public static class DbaNodeRefCodec
{
    public const int MaxIdLength = 1024;
    public const int MaxNameLength = 256;

    /// <summary>The one refusal text: the id is client-supplied, so it is never echoed.</summary>
    public const string InvalidMessage = "This object reference is not valid. Refresh the tree.";

    // Tag alphabets. Numeric: d database, o object, i index, p partition, s schema,
    // f file, g filegroup, n namespace, r relation, t tablespace, c column/stat.
    // Named (base64url): d database, s schema, t table, i index, p partition, f file/tablespace.
    private static readonly IReadOnlyDictionary<BifrostDbProvider, (string Prefix, string NumericTags, string NameTags)> Engines =
        new Dictionary<BifrostDbProvider, (string, string, string)>
        {
            [BifrostDbProvider.SqlServer] = ("mssql", "dosipfgc", ""),
            [BifrostDbProvider.PostgreSql] = ("pg", "dnrtic", "k"),
            [BifrostDbProvider.MySql] = ("mysql", "", "stipf"),
            [BifrostDbProvider.Sqlite] = ("sqlite", "", "stif"),
        };

    public static string Prefix(BifrostDbProvider engine) => Engines[engine].Prefix;

    internal static ArgumentException Invalid() => new(InvalidMessage);

    /// <summary>Starts an id for <paramref name="engine"/>.</summary>
    public static DbaNodeIdBuilder For(BifrostDbProvider engine) => new(engine);

    /// <summary>Parses <paramref name="node"/> for a session on <paramref name="engine"/>.</summary>
    public static DbaNodeId Parse(DbaNodeRef node, BifrostDbProvider engine)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!DbaNodeKinds.All.Contains(node.Kind))
            throw Invalid();
        return Parse(node.Id, engine);
    }

    public static DbaNodeId Parse(string id, BifrostDbProvider engine)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
            throw Invalid();
        var (prefix, numeric, named) = Engines[engine];
        var parts = id.Split(':');
        if (!string.Equals(parts[0], prefix, StringComparison.Ordinal))
            throw Invalid();

        var segments = new List<(char, string)>(parts.Length - 1);
        foreach (var part in parts.Skip(1))
        {
            if (part.Length < 2)
                throw Invalid();
            var tag = part[0];
            var value = part[1..];
            if (segments.Any(s => s.Item1 == tag))
                throw Invalid();
            if (numeric.Contains(tag, StringComparison.Ordinal))
                segments.Add((tag, ParseNumber(value).ToString(CultureInfo.InvariantCulture)));
            else if (named.Contains(tag, StringComparison.Ordinal))
                segments.Add((tag, DecodeName(value)));
            else
                throw Invalid();
        }
        return new DbaNodeId(engine, segments);
    }

    private static long ParseNumber(string value)
    {
        var digits = value.StartsWith('-') ? value[1..] : value;
        if (digits.Length is 0 or > 10 || !digits.All(char.IsAsciiDigit))
            throw Invalid();
        var n = long.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (n < int.MinValue || n > uint.MaxValue)
            throw Invalid();
        return n;
    }

    private static string DecodeName(string value)
    {
        // The id's own length cap bounds the decode; the name cap is checked after it.
        if (!value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw Invalid();
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw Invalid() };
        byte[] bytes;
        try { bytes = Convert.FromBase64String(padded); }
        catch (FormatException) { throw Invalid(); }
        string name;
        try { name = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw Invalid(); }
        if (name.Length is 0 or > MaxNameLength || name.Contains('\0'))
            throw Invalid();
        // Canonical form only: a re-encode must give back the same text.
        if (!string.Equals(EncodeName(name), value, StringComparison.Ordinal))
            throw Invalid();
        return name;
    }

    internal static string EncodeName(string name) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(name)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string Format(BifrostDbProvider engine, IEnumerable<(char Tag, string Value)> segments)
    {
        var (prefix, numeric, _) = Engines[engine];
        var sb = new StringBuilder(prefix);
        foreach (var (tag, value) in segments)
        {
            sb.Append(':').Append(tag);
            sb.Append(numeric.Contains(tag, StringComparison.Ordinal) ? value : EncodeName(value));
        }
        return sb.ToString();
    }
}

/// <summary>Fluent builder for a node-ref id; <see cref="Build"/> validates through the parser.</summary>
public sealed class DbaNodeIdBuilder
{
    private readonly BifrostDbProvider _engine;
    private readonly List<(char, string)> _segments = [];

    internal DbaNodeIdBuilder(BifrostDbProvider engine) => _engine = engine;

    public DbaNodeIdBuilder Number(char tag, long value)
    {
        _segments.Add((tag, value.ToString(CultureInfo.InvariantCulture)));
        return this;
    }

    public DbaNodeIdBuilder Name(char tag, string value)
    {
        _segments.Add((tag, value));
        return this;
    }

    /// <summary>The id text. Throws when a tag is not in the engine's alphabet or a value is out of range.</summary>
    public string Build()
    {
        var id = DbaNodeRefCodec.Format(_engine, _segments);
        DbaNodeRefCodec.Parse(id, _engine);
        return id;
    }

    public DbaNodeRef Ref(string kind) => new(kind, Build());
}
