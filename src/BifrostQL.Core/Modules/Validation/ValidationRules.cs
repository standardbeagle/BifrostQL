using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Modules.Validation;

/// <summary>
/// The .NET parse family a temporal column's string input must satisfy. Derived
/// from the column's database type name so the server can refuse an unparseable
/// date before the database sees it.
/// </summary>
public enum TemporalKind
{
    None,
    DateTime,
    DateTimeOffset,
    DateOnly,
    TimeOnly,
}

/// <summary>
/// The effective declarative validation rules for a column — the single
/// derivation shared by server enforcement
/// (<see cref="ExtendedServerValidationTransformer"/>), client exposure
/// (the <c>_dbSchema</c> meta query) and server-rendered forms, so a rule
/// declared once in schema metadata is enforced and advertised identically
/// everywhere.
///
/// Sources, in precedence order:
///   1. Validation metadata keys (<c>min</c>, <c>max</c>, <c>step</c>,
///      <c>minlength</c>, <c>maxlength</c>, <c>pattern</c>, <c>required</c>, …)
///   2. The database schema itself — varchar length becomes
///      <see cref="MaxLength"/>; NOT NULL (excluding defaulted, identity,
///      computed and auto-populated columns) becomes <see cref="RequiredImplied"/>.
///
/// <see cref="Min"/>/<see cref="Max"/> are kept as raw strings because they
/// may be numeric ("0.01") or temporal ("2020-01-01") depending on the column.
/// </summary>
public sealed record ValidationRules
{
    public string? Min { get; init; }
    public string? Max { get; init; }
    public string? Step { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }

    /// <summary>
    /// What <see cref="MinLength"/> and <see cref="MaxLength"/> count: the column's
    /// <see cref="ColumnDto.TextLengthUnit"/>, so a value is measured the way its engine measures
    /// it (<see cref="TextLength.Measure"/>). <c>_dbSchema</c> publishes it as <c>lengthUnit</c>.
    /// </summary>
    public TextLengthUnit LengthUnit { get; init; } = TextLengthUnit.CodePoints;
    public string? Pattern { get; init; }

    /// <summary>
    /// The refusal for a <see cref="Pattern"/> failure: <c>pattern-message</c>, else the
    /// column's <c>title</c> (the HTML <c>title</c> attribute's role for a pattern), else
    /// null and the caller words its own default.
    /// </summary>
    public string? PatternMessage { get; init; }
    public string? InputType { get; init; }

    /// <summary>
    /// The values a column accepts, from its <c>enum-values</c> metadata (comma-separated,
    /// each entry trimmed), else from the column's native enum type
    /// (<see cref="Model.ColumnDto.NativeEnumValues"/>). <c>_dbSchema</c> publishes this list as
    /// <c>enumValues</c> and server validation refuses a value outside it, so the two never
    /// disagree. Null when the column has neither.
    /// </summary>
    public IReadOnlyList<string>? EnumValues { get; init; }

    /// <summary>
    /// True when <see cref="EnumValues"/> is the column's native enum type, not an
    /// <c>enum-values</c> rule: a value outside it is one the database itself refuses, so server
    /// validation answers it with the database's code (<c>INVALID_VALUE</c>), not a rule's.
    /// </summary>
    public bool EnumValuesAreNative { get; init; }

    /// <summary>
    /// Display labels for <see cref="EnumValues"/>, from <c>enum-labels</c>: one per value, in
    /// the same order. <c>_dbSchema</c> publishes them as <c>enumLabels</c>. Null when the
    /// column declares none.
    /// </summary>
    public IReadOnlyList<string>? EnumLabels { get; init; }

    /// <summary>
    /// The one reading of <c>enum-values</c>: comma-separated, each entry trimmed. Null when
    /// the key is absent.
    /// </summary>
    public static IReadOnlyList<string>? ParseEnumValues(string? raw)
        => raw?.Split(',').Select(v => v.Trim()).ToArray();

    /// <summary>
    /// The one reading of <c>enum-labels</c> against the <c>enum-values</c> of the same rule
    /// (<see cref="ParseEnumValues"/>): comma-separated, trimmed, one label per value in
    /// order. Null when the key is absent. Throws <see cref="InvalidOperationException"/>
    /// when there are labels but no values, or the counts differ: labels map to values by
    /// position, so a label without a value, or a value without a label, would shift every
    /// label after it onto the wrong value. ModelConfigValidator calls this at load.
    /// </summary>
    public static IReadOnlyList<string>? ParseEnumLabels(IReadOnlyList<string>? values, string? raw)
    {
        if (raw is null)
            return null;
        var labels = raw.Split(',').Select(v => v.Trim()).ToArray();
        if (values is null)
            throw new InvalidOperationException(
                $"'{MetadataKeys.Enum.Labels}' needs '{MetadataKeys.Enum.Values}' on the same rule: labels name values by position.");
        if (labels.Length != values.Count)
            throw new InvalidOperationException(
                $"'{MetadataKeys.Enum.Labels}' has {labels.Length} label(s) for {values.Count} value(s) in '{MetadataKeys.Enum.Values}'; " +
                "give one label per value, in the same order.");
        return labels;
    }

    /// <summary>
    /// Declared byte length of a binary column (varbinary(16), binary(8)), from
    /// the schema. Kept apart from <see cref="MaxLength"/>, which counts
    /// characters — a base64 client string is longer than the bytes it encodes.
    /// </summary>
    public int? BinaryMaxLength { get; init; }

    /// <summary>Declared precision of an exact numeric column, from the schema.</summary>
    public int? NumericPrecision { get; init; }

    /// <summary>Declared scale paired with <see cref="NumericPrecision"/>.</summary>
    public int? NumericScale { get; init; }

    /// <summary>The temporal parse family for the column's type, else None.</summary>
    public TemporalKind TemporalKind { get; init; }

    /// <summary>Required explicitly via the <c>required</c> metadata key. Drives server enforcement.</summary>
    public bool RequiredExplicit { get; init; }

    /// <summary>
    /// Required because the column is NOT NULL and the value cannot come from
    /// elsewhere (no default, not identity, not computed, not auto-populated) —
    /// <see cref="ColumnDto.RequiresInsertValue"/>, the rule the insert input
    /// type also reads. Drives client UI hints. On the server the insert input type refuses the
    /// omitted column, and the validator an explicit null.
    /// </summary>
    public bool RequiredImplied { get; init; }

    /// <summary>Effective client-facing required flag.</summary>
    public bool Required => RequiredExplicit || RequiredImplied;

    public static ValidationRules ForColumn(ColumnDto column)
    {
        // An enum-values rule wins; else a native enum's own values (a PostgreSQL enum type, a
        // MySQL ENUM column), which the database enforces anyway.
        var declaredEnumValues = ParseEnumValues(column.GetMetadataValue(MetadataKeys.Enum.Values));
        var enumValues = declaredEnumValues ?? column.NativeEnumValues;
        var metadataMaxLength = DeclaredLength(column, MetadataKeys.Validation.MaxLength);
        // The captured schema length counts characters for character types and
        // bytes for binary ones; route it to the matching rule so a character
        // count is never compared against a byte budget (or vice versa).
        var isBinary = IsBinaryType(column.DataType);
        var schemaLength = column.CharacterMaxLength ?? DeclaredTypeFacts.CharacterMaxLength(column.DataType);
        return new ValidationRules
        {
            BinaryMaxLength = isBinary ? schemaLength : null,
            NumericPrecision = column.NumericPrecision
                ?? DeclaredTypeFacts.PrecisionScale(column.DataType).Precision,
            NumericScale = column.NumericScale
                ?? DeclaredTypeFacts.PrecisionScale(column.DataType).Scale,
            TemporalKind = TemporalKindOf(column.EffectiveDataType),
            Min = Clean(column.GetMetadataValue(MetadataKeys.Validation.Min)),
            Max = Clean(column.GetMetadataValue(MetadataKeys.Validation.Max)),
            Step = Clean(column.GetMetadataValue(MetadataKeys.Validation.Step)),
            MinLength = DeclaredLength(column, MetadataKeys.Validation.MinLength),
            MaxLength = metadataMaxLength ?? (isBinary ? null : schemaLength),
            LengthUnit = column.TextLengthUnit,
            Pattern = DeclaredPattern(column),
            PatternMessage = Clean(column.GetMetadataValue(MetadataKeys.Validation.PatternMessage))
                ?? Clean(column.GetMetadataValue(MetadataKeys.DataType.Title)),
            EnumValues = enumValues,
            EnumValuesAreNative = declaredEnumValues is null && enumValues is not null,
            EnumLabels = ParseEnumLabels(enumValues, column.GetMetadataValue(MetadataKeys.Enum.Labels)),
            InputType = Clean(column.GetMetadataValue(MetadataKeys.Validation.InputType)),
            // Recognize the shared on/off switch vocabulary (true/on/yes/1/enabled…)
            // rather than only the literal "true"/"enabled", so a plausibly-truthy
            // `required` value is not silently treated as not-required.
            RequiredExplicit = Utils.MetadataSwitch.Parse(
                column.GetMetadataValue(MetadataKeys.Validation.Required), defaultValue: false),
            RequiredImplied = column.RequiresInsertValue
                && column.GetMetadataValue(MetadataKeys.AutoPopulate.Marker) == null,
        };
    }

    /// <summary>
    /// The one reading of <c>minlength</c> and <c>maxlength</c> (<paramref name="key"/>): null when
    /// absent, an <see cref="InvalidOperationException"/> when it is no positive integer.
    /// ModelConfigValidator calls this at load.
    /// </summary>
    internal static int? DeclaredLength(ColumnDto column, string key)
        => Utils.MetadataNumber.PositiveIntOrNull(column.GetMetadataValue(key), key);

    /// <summary>The one reading of <c>pattern</c>: trimmed, null when absent or blank.</summary>
    internal static string? DeclaredPattern(ColumnDto column) => Clean(column.GetMetadataValue(MetadataKeys.Validation.Pattern));

    /// <summary>Min as a decimal bound, when it parses as one.</summary>
    public bool TryMinDecimal(out decimal value) => TryDecimalStr(Min, out value);

    /// <summary>Max as a decimal bound, when it parses as one.</summary>
    public bool TryMaxDecimal(out decimal value) => TryDecimalStr(Max, out value);

    /// <summary>Step as a decimal increment, when it parses as one.</summary>
    public bool TryStepDecimal(out decimal value) => TryDecimalStr(Step, out value);

    /// <summary>Min as a date/time bound, when it parses as one (ISO 8601 recommended).</summary>
    public bool TryMinDate(out DateTime value) => TryDateStr(Min, out value);

    /// <summary>Max as a date/time bound, when it parses as one (ISO 8601 recommended).</summary>
    public bool TryMaxDate(out DateTime value) => TryDateStr(Max, out value);

    /// <summary>
    /// Extracts the declared length from VARCHAR(255)-style type names;
    /// null for unbounded types like NVARCHAR(max).
    /// </summary>
    public static int? ExtractDbMaxLength(string? dataType)
    {
        if (string.IsNullOrEmpty(dataType))
            return null;

        // Only character types carry a usable length: DECIMAL(10,2) etc. must not
        // surface "10" as a string length.
        var normalized = dataType.TrimStart().ToUpperInvariant();
        if (!normalized.StartsWith("VARCHAR") && !normalized.StartsWith("NVARCHAR") &&
            !normalized.StartsWith("CHAR") && !normalized.StartsWith("NCHAR") &&
            !normalized.StartsWith("CHARACTER"))
            return null;

        var openParen = dataType.IndexOf('(');
        if (openParen < 0)
            return null;
        var closeParen = dataType.IndexOf(')', openParen);
        if (closeParen < 0)
            return null;

        var lengthStr = dataType.Substring(openParen + 1, closeParen - openParen - 1).Trim();
        return int.TryParse(lengthStr, out var length) && length > 0 ? length : null;
    }

    /// <summary>
    /// Binary column types across the supported engines. The captured schema
    /// length for these counts BYTES, so it feeds <see cref="BinaryMaxLength"/>,
    /// never the character <see cref="MaxLength"/>.
    /// </summary>
    public static bool IsBinaryType(string? dataType)
    {
        var normalized = BaseTypeName(dataType);
        return normalized is "binary" or "varbinary" or "bytea" or "image"
            or "blob" or "tinyblob" or "mediumblob" or "longblob";
    }

    /// <summary>
    /// Floating-point column types across the supported engines (the columns that can hold a
    /// NaN or an infinity on the engines that store them).
    /// </summary>
    public static bool IsFloatingPointType(string? dataType)
        => BaseTypeName(dataType) is "real" or "float" or "float4" or "float8" or "double" or "double precision";

    /// <summary>
    /// Maps a database type name to its temporal parse family. Postgres reports
    /// verbose names ("timestamp without time zone"), so timestamp/time match on
    /// the leading word and "with time zone" upgrades to an offset-aware kind.
    /// </summary>
    public static TemporalKind TemporalKindOf(string? dataType)
    {
        var normalized = StringNormalizer.NormalizeType(dataType);
        var baseName = BaseTypeName(dataType);
        if (baseName is "datetimeoffset")
            return TemporalKind.DateTimeOffset;
        if (baseName is "datetime" or "datetime2" or "smalldatetime")
            return TemporalKind.DateTime;
        if (normalized.StartsWith("timestamp"))
            return normalized.Contains("with time zone") ? TemporalKind.DateTimeOffset : TemporalKind.DateTime;
        if (baseName is "date")
            return TemporalKind.DateOnly;
        if (normalized.StartsWith("time"))
            return TemporalKind.TimeOnly;
        return TemporalKind.None;
    }

    internal static string BaseTypeName(string? dataType)
    {
        var normalized = StringNormalizer.NormalizeType(dataType);
        var paren = normalized.IndexOf('(');
        return paren >= 0 ? normalized[..paren].TrimEnd() : normalized;
    }

    private static string? Clean(string? raw) => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private static bool TryDecimalStr(string? raw, out decimal value)
    {
        value = 0;
        return raw != null && decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryDateStr(string? raw, out DateTime value)
    {
        value = default;
        return raw != null && DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
    }
}
