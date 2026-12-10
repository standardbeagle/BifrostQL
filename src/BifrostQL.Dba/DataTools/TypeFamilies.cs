using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;

namespace BifrostQL.Dba.DataTools;

/// <summary>
/// The fixed map from each engine's type names to the column-search type families (spec G1).
/// The server engines filter with it in SQL, as a parameter list of these constant names; SQLite
/// declares free-form types, so its family comes from the type's affinity words.
/// </summary>
public static class TypeFamilies
{
    public const string Text = "text", Number = "number", Date = "date", Binary = "binary", Bool = "bool",
        Json = "json", Uuid = "uuid", Other = "other";

    private static readonly IReadOnlyDictionary<string, string[]> SqlServer = new Dictionary<string, string[]>
    {
        [Text] = ["char", "varchar", "nchar", "nvarchar", "text", "ntext", "sysname"],
        [Number] = ["tinyint", "smallint", "int", "bigint", "decimal", "numeric", "float", "real", "money", "smallmoney"],
        [Date] = ["date", "datetime", "datetime2", "smalldatetime", "datetimeoffset", "time"],
        [Binary] = ["binary", "varbinary", "image", "timestamp", "rowversion"],
        [Bool] = ["bit"],
        [Json] = ["json"],
        [Uuid] = ["uniqueidentifier"],
    };

    private static readonly IReadOnlyDictionary<string, string[]> Postgres = new Dictionary<string, string[]>
    {
        // Both spellings: the catalog's udt names (column search) and information_schema's
        // data_type, which the model carries (profile, view diff).
        [Text] = ["text", "varchar", "bpchar", "char", "name", "citext", "character varying", "character"],
        [Number] = ["int2", "int4", "int8", "numeric", "float4", "float8", "money", "oid",
            "smallint", "integer", "bigint", "decimal", "real", "double precision"],
        [Date] = ["date", "timestamp", "timestamptz", "time", "timetz", "interval",
            "timestamp without time zone", "timestamp with time zone", "time without time zone", "time with time zone"],
        [Binary] = ["bytea"],
        [Bool] = ["bool", "boolean"],
        [Json] = ["json", "jsonb"],
        [Uuid] = ["uuid"],
    };

    private static readonly IReadOnlyDictionary<string, string[]> MySql = new Dictionary<string, string[]>
    {
        [Text] = ["char", "varchar", "tinytext", "text", "mediumtext", "longtext", "enum", "set"],
        [Number] = ["tinyint", "smallint", "mediumint", "int", "integer", "bigint", "decimal", "numeric", "float", "double", "real"],
        [Date] = ["date", "datetime", "timestamp", "time", "year"],
        [Binary] = ["binary", "varbinary", "tinyblob", "blob", "mediumblob", "longblob"],
        [Bool] = ["bit", "bool", "boolean"],
        [Json] = ["json"],
        [Uuid] = [],
    };

    /// <summary>The type names of <paramref name="family"/> on a server engine (empty for SQLite and for <c>other</c>).</summary>
    public static IReadOnlyList<string> NamesOf(BifrostDbProvider engine, string family) =>
        MapOf(engine) is { } map && map.TryGetValue(family, out var names) ? names : [];

    /// <summary>Every type name a server engine's map knows (what <c>other</c> excludes).</summary>
    public static IReadOnlyList<string> AllNames(BifrostDbProvider engine) =>
        MapOf(engine)?.Values.SelectMany(n => n).Distinct(StringComparer.Ordinal).ToArray() ?? [];

    private static IReadOnlyDictionary<string, string[]>? MapOf(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer => SqlServer,
        BifrostDbProvider.PostgreSql => Postgres,
        BifrostDbProvider.MySql => MySql,
        _ => null,
    };

    /// <summary>The family of <paramref name="typeName"/> as the engine's catalog spells it.</summary>
    public static string FamilyOf(BifrostDbProvider engine, string? typeName)
    {
        var name = Normalize(typeName);
        if (engine == BifrostDbProvider.Sqlite)
            return SqliteFamily(name);
        var map = MapOf(engine)!;
        foreach (var (family, names) in map)
        {
            if (names.Contains(name, StringComparer.Ordinal))
                return family;
        }
        return Other;
    }

    /// <summary>Lower-case, without a length or precision suffix (<c>varchar(50)</c> is <c>varchar</c>).</summary>
    public static string Normalize(string? typeName)
    {
        var name = StringNormalizer.NormalizeType(typeName);
        var paren = name.IndexOf('(');
        return (paren >= 0 ? name[..paren] : name).Trim();
    }

    /// <summary>
    /// SQLite's declared type, read the way its affinity rules read it, with the names people
    /// write for dates, booleans, JSON and GUIDs picked out first.
    /// </summary>
    private static string SqliteFamily(string name)
    {
        if (name.Length == 0 || name.Contains("blob", StringComparison.Ordinal)) return Binary;
        if (name.Contains("bool", StringComparison.Ordinal) || name == "bit") return Bool;
        if (name.Contains("json", StringComparison.Ordinal)) return Json;
        if (name.Contains("uuid", StringComparison.Ordinal) || name.Contains("guid", StringComparison.Ordinal)
            || name == "uniqueidentifier") return Uuid;
        if (name.Contains("date", StringComparison.Ordinal) || name.Contains("time", StringComparison.Ordinal)) return Date;
        if (name.Contains("int", StringComparison.Ordinal)) return Number;
        if (name.Contains("char", StringComparison.Ordinal) || name.Contains("clob", StringComparison.Ordinal)
            || name.Contains("text", StringComparison.Ordinal)) return Text;
        if (name.Contains("real", StringComparison.Ordinal) || name.Contains("floa", StringComparison.Ordinal)
            || name.Contains("doub", StringComparison.Ordinal) || name.Contains("num", StringComparison.Ordinal)
            || name.Contains("dec", StringComparison.Ordinal)) return Number;
        return Other;
    }
}
