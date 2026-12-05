using System.Globalization;
using System.Text;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>How a museum column's value is compared across front doors.</summary>
public enum Kind
{
    Int,
    Decimal,
    Double,
    Single,
    Bool,
    Text,
    Bytes,
    Date,
    Time,
    DateTime,
    DateTimeOffset,
    Guid,
    Json,
    /// <summary>Text the database normalises (xml, interval, arrays, enums, points): front doors must agree with the oracle's text.</summary>
    Opaque,
}

/// <summary>
/// One column of the museum's <c>artifacts</c> table: its DDL type on one engine, how it compares,
/// and the value each exhibit row (ids 0..4) holds. A null <see cref="Values"/> marks a column the
/// database fills (computed, generated, rowversion) that the GraphQL insert must leave out.
/// </summary>
public sealed record MuseumColumn(string Name, string Ddl, Kind Kind, object?[]? Values, bool ExactWriteCheck = true)
{
    public bool Writable => Values is not null;
}

/// <summary>A single-type (or composite) key table: rows addressed only by their key.</summary>
public sealed record KeyTable(string Name, KeyPart[] Parts, object?[][] Keys);

public sealed record KeyPart(string Column, string Ddl, Kind Kind);

/// <summary>
/// A BifrostQL bug the museum exposes on one engine and cannot fix here. <see cref="Cells"/> are
/// the (door, row, column) cells the main facts leave out because of it ("*" as row means every
/// row); <see cref="BrokenDoors"/> are doors that fault outright, which the main facts skip.
/// <see cref="Facts"/> name the facts that assert the bug's cells; the <c>KnownBug</c> theory
/// re-runs them with only this bug's exclusions lifted (skipped as "BUG: ..." unless
/// TYPEMUSEUM_RUN_BUGS=1).
/// </summary>
public sealed record KnownBug(string Id, string Description, string[] Facts, (string Door, string Row, string Column)[] Cells, string[]? BrokenDoors = null)
{
    public static (string, string, string)[] AllRows(string door, params string[] columns) => columns.Select(c => (door, "*", c)).ToArray();
}

/// <summary>
/// The exhibit rows. Row 0 holds each type's minimum, row 1 its maximum, row 2 zero (and negative
/// zero / epoch / empty), row 3 NULL everywhere, row 4 the exotic values: 4-byte emoji, text next to
/// the surrogate range, DST-transition timestamps, 100 ns fractions, every byte value, and a value
/// longer than the raw-wire inbound frame caps (1 MiB) but inside every documented reply bound.
/// </summary>
public static class Exhibits
{
    public const int Rows = 5;

    /// <summary>1.5 MiB: past pgwire's and RESP's 1 MiB inbound frame caps, under gRPC's 4 MB client default.</summary>
    public const int LongLength = 1_572_864;

    public static readonly string Emoji = "\U0001F3DB️ museum \U0001D11E café é İıß 中文";

    /// <summary>The last BMP code point below the surrogates, the first after them, and U+FFFD.</summary>
    public static readonly string SurrogateAdjacent = "퟿�|￿";

    public static readonly string LongText = BuildLongText();

    public static readonly byte[] EveryByte = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

    public static readonly byte[] LongBytes = BuildLongBytes();

    public static readonly byte[] Ff300 = Enumerable.Repeat((byte)0xFF, 300).ToArray();

    private static string BuildLongText()
    {
        // Mixed widths so a UTF-8 vs UTF-16 length confusion would cut it short.
        var sb = new StringBuilder(LongLength);
        var pieces = new[] { "a", "é", "中", "\U0001F3DB" };
        var i = 0;
        while (sb.Length < LongLength)
            sb.Append(pieces[i++ % pieces.Length]);
        return sb.ToString(0, LongLength - (char.IsHighSurrogate(sb[LongLength - 1]) ? 1 : 0));
    }

    private static byte[] BuildLongBytes()
    {
        var rng = new Random(20261204);
        var bytes = new byte[LongLength];
        rng.NextBytes(bytes);
        return bytes;
    }

    public static DateTime Dt(string iso) => DateTime.ParseExact(iso, ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"], CultureInfo.InvariantCulture, DateTimeStyles.None);
    public static DateTimeOffset Dto(string iso) => DateTimeOffset.ParseExact(iso, ["yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"], CultureInfo.InvariantCulture, DateTimeStyles.None);
    public static DateOnly D(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static TimeSpan T(string text) => TimeSpan.ParseExact(text, [@"hh\:mm\:ss", @"hh\:mm\:ss\.FFFFFFF"], CultureInfo.InvariantCulture, System.Globalization.TimeSpanStyles.None);
    public static Guid G(string text) => Guid.Parse(text);
}
