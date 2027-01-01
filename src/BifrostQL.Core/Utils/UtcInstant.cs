namespace BifrostQL.Core.Utils;

/// <summary>
/// The instant a stored <see cref="DateTime"/> names. A provider returns a column that has no zone
/// (<c>datetime2</c>, <c>timestamp without time zone</c>) with <see cref="DateTimeKind.Unspecified"/>,
/// and BifrostQL reads such a value as UTC everywhere. <see cref="DateTime.ToUniversalTime"/> reads
/// it as the host's local time instead, so the answer moved with the machine's zone; call this
/// before publishing or comparing a stored time.
/// </summary>
internal static class UtcInstant
{
    public static DateTime Of(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
