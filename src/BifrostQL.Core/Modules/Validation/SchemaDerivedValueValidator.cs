using System.Globalization;
using BifrostQL.Core.Model;

namespace BifrostQL.Core.Modules.Validation;

/// <summary>
/// The schema-derived value checks shared by every server surface that
/// validates a column value — the mutation transformer chain
/// (<see cref="ExtendedServerValidationTransformer"/>, covering GraphQL and all
/// protocol adapters) and the server-rendered form validator
/// (<c>BifrostFormValidator</c>). One implementation, so a value refused on one
/// surface can never pass another: anything the engine would reject on type
/// grounds (unparseable datetime, integer overflow, decimal precision overflow,
/// oversized binary) is refused with a clear per-field message before SQL runs.
/// </summary>
public static class SchemaDerivedValueValidator
{
    /// <summary>
    /// Runs every schema-derived check for one column value, appending messages
    /// prefixed with <paramref name="label"/> (the surface's field label — the
    /// GraphQL name in the pipeline, the form label in server-rendered forms).
    /// </summary>
    public static void Validate(
        string label, ColumnDto column, ValidationRules rules, object? value,
        ITypeMapper typeMapper, List<string> errors)
    {
        ValidateTemporal(label, column, rules, value, typeMapper, errors);
        ValidateIntegerRange(label, column, value, typeMapper, errors);
        ValidateDecimalPrecision(label, rules, value, errors);
        ValidateBinaryLength(label, rules, value, errors);
        ValidateIdentifierText(label, column, value, errors);
    }

    /// <summary>
    /// A GUID column (<c>uniqueidentifier</c>, <c>uuid</c>) and a network-address column
    /// (<c>inet</c>, <c>cidr</c>) take text on the wire. Text that is not a GUID or an IP
    /// address reached the engine and came back as the generic "A database error occurred",
    /// with no field named (H-30). A PostgreSQL <c>interval</c> column is the same case: text
    /// the engine cannot read came back INVALID_VALUE with no field named. Refused here with
    /// the field's own message; the client's <c>validateField</c> (<c>@bifrostql/react</c>)
    /// applies the same rule.
    /// </summary>
    private static void ValidateIdentifierText(string label, ColumnDto column, object? value, List<string> errors)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text))
            return;
        switch (ValidationRules.BaseTypeName(column.EffectiveDataType))
        {
            case "uniqueidentifier" or "uuid":
                if (!Guid.TryParse(text.Trim(), out _) && !PostgresUuidText.IsMatch(text.Trim()))
                    errors.Add($"{label} must be a valid GUID (for example 3f2504e0-4f89-11d3-9a0c-0305e82c3301).");
                break;
            case "inet" or "cidr":
                if (!IsNetworkAddress(text.Trim()))
                    errors.Add($"{label} must be a valid IP address (for example 192.168.0.1 or 10.0.0.0/8).");
                break;
            case "interval":
                if (!IsInterval(text.Trim()))
                    errors.Add($"{label} {IntervalMessage}");
                break;
        }
    }

    /// <summary>
    /// PostgreSQL's uuid input beyond <see cref="Guid.TryParse(string?, out Guid)"/>'s forms: 32 hex
    /// digits with a hyphen allowed after any group of four (<c>aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa</c>),
    /// optionally in braces. PostgreSQL reads it as the same uuid, so it is not refused.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex PostgresUuidText = new(
        "^(?:[0-9a-f]{4}(?:-?[0-9a-f]{4}){7}|\\{[0-9a-f]{4}(?:-?[0-9a-f]{4}){7}\\})\\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant
        | System.Text.RegularExpressions.RegexOptions.NonBacktracking,
        System.Text.RegularExpressions.Regex.InfiniteMatchTimeout);

    /// <summary>The refusal for text that is not an interval; the client's <c>validateField</c> words it the same.</summary>
    internal const string IntervalMessage = "must be a valid interval (for example 1 day 02:30:00, 3 hours or P1DT2H30M).";

    // PostgreSQL's interval input (8.5.4): `[@] quantity unit [quantity unit ...] [ago]`, where a
    // quantity is a signed number with an optional unit (1 day, 1day, 3 hrs, -1.5 hours; a bare
    // number is seconds), a time (10:00, 1:02:03.5) or a year-month pair (1-2), and ISO 8601 with
    // designators (P1Y2M3DT4H5M6S, PT1H, P1W) or in the alternative form (P0001-02-03T04:05:06).
    // Broad on purpose: refusing text the engine would read is worse than letting it refuse.
    // The value is the client's, so the match is linear-time with no wall-clock timeout
    // (protocol-adapter-security invariant 1), which rules out lookarounds: an ISO form's
    // "at least one part" is spelled as alternatives.
    private const string IntervalNumber = @"[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)";
    private const string IntervalUnit =
        @"(?:microseconds?|milliseconds?|seconds?|minutes?|hours?|days?|weeks?|months?|years?|decades?|centur(?:y|ies)|millenni(?:um|ums|a)"
        + @"|usecs?|us|msecs?|ms|secs?|s|mins?|m|hrs?|h|d|w|mons?|yrs?|y|decs?|cent|c|mils?)";
    private const string IntervalToken =
        @"(?:[+-]?[0-9]+:[0-9]+(?::[0-9]+(?:\.[0-9]*)?)?|[+-]?[0-9]+-[0-9]+|" + IntervalNumber + @"(?:\s*" + IntervalUnit + ")?)";
    private const string N = IntervalNumber;
    private const string IsoDate = "(?:" + N + "Y(?:" + N + "M)?(?:" + N + "W)?(?:" + N + "D)?|" + N + "M(?:" + N + "W)?(?:" + N + "D)?|" + N + "W(?:" + N + "D)?|" + N + "D)";
    private const string IsoTime = "T(?:" + N + "H(?:" + N + "M)?(?:" + N + "S)?|" + N + "M(?:" + N + "S)?|" + N + "S)";
    private static readonly System.Text.RegularExpressions.Regex IntervalText = new(
        @"^(?:@\s*)?" + IntervalToken + @"(?:\s+" + IntervalToken + @")*(?:\s+ago)?\z"
        + "|^P(?:" + IsoDate + "(?:" + IsoTime + ")?|" + IsoTime + @")\z"
        + @"|^P[0-9]+-[0-9]+-[0-9]+(?:T[0-9]+:[0-9]+:[0-9]+(?:\.[0-9]*)?)?\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant
        | System.Text.RegularExpressions.RegexOptions.NonBacktracking,
        System.Text.RegularExpressions.Regex.InfiniteMatchTimeout);

    /// <summary>Whether <paramref name="text"/> reads as a PostgreSQL <c>interval</c> (see <see cref="IntervalText"/>).</summary>
    internal static bool IsInterval(string text) => IntervalText.IsMatch(text);

    private static bool IsNetworkAddress(string text)
    {
        var slash = text.IndexOf('/');
        var address = slash >= 0 ? text[..slash] : text;
        if (!System.Net.IPAddress.TryParse(address, out var ip))
            return false;
        // TryParse also reads "1" as 0.0.0.1 and "10.1" as 10.0.0.1; the engine
        // wants four dotted parts or colon notation.
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && address.Split('.').Length != 4)
            return false;
        if (slash < 0)
            return true;
        var max = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        return int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            && prefix >= 0 && prefix <= max;
    }

    /// <summary>
    /// A temporal column's mutation input is a String on the wire (see
    /// ITypeMapper.GetGraphQlInsertTypeName), so nothing upstream has proven it
    /// parses. Refuse unparseable text, then refuse values outside the engine's
    /// storable range for the type (SQL Server datetime's 1753 floor, MySQL
    /// timestamp's 2038 ceiling) via the dialect's type mapper.
    /// </summary>
    private static void ValidateTemporal(
        string label, ColumnDto column, ValidationRules rules, object? value,
        ITypeMapper typeMapper, List<string> errors)
    {
        if (rules.TemporalKind == TemporalKind.None)
            return;

        DateTime? comparable = null;
        if (value is string text)
        {
            var (parsed, ok) = ParseTemporal(rules.TemporalKind, text);
            if (!ok)
            {
                errors.Add($"{label} must be a valid {TemporalNoun(rules.TemporalKind)} (ISO 8601).");
                return;
            }
            comparable = parsed;
        }
        else if (TryDate(value, out var dateValue))
        {
            comparable = dateValue;
        }

        if (comparable is null || rules.TemporalKind == TemporalKind.TimeOnly)
            return;

        if (typeMapper.GetTemporalRange(column.EffectiveDataType) is { } range
            && (comparable < range.Min || comparable > range.Max))
            errors.Add($"{label} must be between {range.Min:yyyy-MM-dd} and {range.Max:yyyy-MM-dd}.");
    }

    private static (DateTime? Value, bool Ok) ParseTemporal(TemporalKind kind, string text)
    {
        switch (kind)
        {
            case TemporalKind.DateTimeOffset:
                return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)
                    ? (dto.UtcDateTime, true)
                    : (null, false);
            case TemporalKind.DateOnly:
                // A full ISO datetime is accepted for a date column (engines cast it);
                // DateTime.TryParse covers both the bare date and the datetime forms.
                return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? (d.Date, true)
                    : (null, false);
            case TemporalKind.TimeOnly:
                return TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out _)
                       || TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out _)
                    ? (null, true)
                    : (null, false);
            default:
                return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                    ? (dt, true)
                    : (null, false);
        }
    }

    private static string TemporalNoun(TemporalKind kind) => kind switch
    {
        TemporalKind.DateOnly => "date",
        TemporalKind.TimeOnly => "time",
        _ => "date/time",
    };

    /// <summary>
    /// Refuses values outside the engine's storable range for the column's
    /// integer type, and non-integral values on integer columns. GraphQL scalar
    /// coercion already bounds the GraphQL path; protocol adapters (RESP, MCP,
    /// pgwire) and form posts reach validation without it, so the check must
    /// live here to hold for every access method.
    /// </summary>
    private static void ValidateIntegerRange(
        string label, ColumnDto column, object? value, ITypeMapper typeMapper, List<string> errors)
    {
        if (typeMapper.GetIntegerRange(column.EffectiveDataType) is not { } range)
            return;
        if (value is bool)
            return;
        if (!TryDecimal(value, out var numeric))
        {
            // A non-numeric value on an integer column can only fail downstream.
            if (value is string)
                errors.Add($"{label} must be a whole number.");
            return;
        }

        if (decimal.Truncate(numeric) != numeric)
            errors.Add($"{label} must be a whole number.");
        else if (numeric < range.Min || numeric > range.Max)
            errors.Add($"{label} must be between {range.Min} and {range.Max}.");
    }

    /// <summary>
    /// Refuses a value whose integer part cannot fit the column's declared
    /// precision/scale — the overflow every engine rejects. Excess FRACTIONAL
    /// digits are deliberately allowed: engines round scale on write, and
    /// refusing what the engine accepts would break existing clients.
    /// </summary>
    private static void ValidateDecimalPrecision(
        string label, ValidationRules rules, object? value, List<string> errors)
    {
        if (rules.NumericPrecision is not { } precision)
            return;
        if (!TryDecimal(value, out var numeric))
            return;

        var scale = rules.NumericScale ?? 0;
        var integerDigits = Math.Max(precision - scale, 0);
        var limit = IntegerPartLimit(integerDigits);
        var integerPart = Math.Abs(decimal.Truncate(numeric));
        if (integerPart >= limit)
            errors.Add(
                $"{label} must have at most {integerDigits} digits before the decimal point.");
    }

    // 10^digits as a decimal without Math.Pow's double rounding; digits is at
    // most precision (<= 38), and 10^29 already exceeds decimal.MaxValue, at
    // which point no representable value can overflow the column.
    private static decimal IntegerPartLimit(int digits)
    {
        if (digits >= 29)
            return decimal.MaxValue;
        var limit = 1m;
        for (var i = 0; i < digits; i++)
            limit *= 10m;
        return limit;
    }

    /// <summary>
    /// Refuses binary payloads longer than the column's declared byte length.
    /// Raw bytes are measured directly; a string is measured by its decoded
    /// base64 length when it parses as base64 (the wire form clients send),
    /// otherwise left for the engine to arbitrate.
    /// </summary>
    private static void ValidateBinaryLength(
        string label, ValidationRules rules, object? value, List<string> errors)
    {
        if (rules.BinaryMaxLength is not { } maxBytes)
            return;

        int? byteLength = value switch
        {
            byte[] bytes => bytes.Length,
            string text when TryBase64Length(text, out var decoded) => decoded,
            _ => null,
        };
        if (byteLength > maxBytes)
            errors.Add($"{label} must be at most {maxBytes} bytes.");
    }

    private static bool TryBase64Length(string text, out int decodedLength)
    {
        var buffer = new byte[(text.Length / 4 + 1) * 3];
        if (Convert.TryFromBase64String(text, buffer, out decodedLength))
            return true;
        decodedLength = 0;
        return false;
    }

    internal static bool TryDate(object? raw, out DateTime value)
    {
        switch (raw)
        {
            case DateTime dt:
                value = dt;
                return true;
            case DateTimeOffset dto:
                value = dto.UtcDateTime;
                return true;
            case DateOnly d:
                value = d.ToDateTime(TimeOnly.MinValue);
                return true;
            default:
                value = default;
                return false;
        }
    }

    internal static bool TryDecimal(object? raw, out decimal value)
    {
        if (raw == null || raw is DBNull)
        {
            value = 0;
            return false;
        }

        return decimal.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }
}
