using System.Text.Json.Serialization;

namespace BifrostQL.Dba.Contracts;

/// <summary>
/// A server-issued handle to a catalog object (spec 3.3). <see cref="Id"/> is opaque to the
/// client (<c>mssql:d5:o1234567:i2</c>, <c>pg:d16384:r24576</c>,
/// <c>mysql:s&lt;b64&gt;:t&lt;b64&gt;</c>); <see cref="Safety.DbaNodeRefCodec"/> parses it strictly and
/// every use re-resolves it against the catalog with parameters.
/// </summary>
public sealed record DbaNodeRef(string Kind, string Id);

/// <summary>The node kinds a <see cref="DbaNodeRef"/> may name.</summary>
public static class DbaNodeKinds
{
    public const string Server = "server";
    public const string Database = "database";
    public const string Filegroup = "filegroup";
    public const string Tablespace = "tablespace";
    public const string File = "file";
    public const string Schema = "schema";
    public const string Table = "table";
    public const string View = "view";
    public const string Index = "index";
    public const string Partition = "partition";
    public const string Statistic = "statistic";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Server, Database, Filegroup, Tablespace, File, Schema, Table, View, Index, Partition, Statistic,
    };
}

/// <summary>The unit a column's values are in, so the frontend formats them without branching on engine.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DbaUnit>))]
public enum DbaUnit
{
    [JsonStringEnumMemberName("bytes")] Bytes,
    [JsonStringEnumMemberName("count")] Count,
    [JsonStringEnumMemberName("ms")] Milliseconds,
    [JsonStringEnumMemberName("µs")] Microseconds,
    [JsonStringEnumMemberName("pct")] Percent,
    [JsonStringEnumMemberName("text")] Text,
    [JsonStringEnumMemberName("time")] Time,
}

/// <summary>One column of an engine-specific row set. <paramref name="Estimated"/> labels the values "≈".</summary>
public sealed record DbaColumnSpec(string Key, string Label, DbaUnit Unit, bool? Estimated = null);

/// <summary>
/// One row of an engine-specific row set: values keyed by <see cref="DbaColumnSpec.Key"/>.
/// Values are strings, numbers, booleans or null (times are ISO-8601 strings).
/// </summary>
public sealed record DbaRow(DbaNodeRef? Ref, IReadOnlyDictionary<string, object?> Values);

/// <summary>A labelled property of a node or query (the detail panels).</summary>
public sealed record DbaProperty(string Label, string? Value, DbaUnit? Unit = null);

/// <summary>A table the loaded BifrostQL model can open in the grid.</summary>
public sealed record DbaTableName(string Schema, string Name);
