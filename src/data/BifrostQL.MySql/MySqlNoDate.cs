using System.Runtime.CompilerServices;
using MySqlConnector;

namespace BifrostQL.MySql;

/// <summary>
/// Recognizes a stored MySQL date that no calendar has: the zero date (<c>0000-00-00</c>), for
/// which MySqlConnector's <c>GetValue</c> throws <see cref="InvalidCastException"/>, and a date with
/// a zero month or day (<c>2026-00-00</c>) or year zero, for which it throws
/// <see cref="FormatException"/>. The driver gives no other form of the cell. Registered with
/// <see cref="Core.Resolvers.DbCell"/> when this assembly loads.
/// </summary>
internal static class MySqlNoDate
{
#pragma warning disable CA2255 // A library registering its provider's reader with Core is what the initializer is for.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => Core.Resolvers.DbCell.RegisterNoDateTest(typeof(MySqlDataReader),
        (reader, ordinal, error) => error is InvalidCastException or FormatException
            && reader.GetFieldType(ordinal) is { } type && (type == typeof(DateTime) || type == typeof(MySqlDateTime)));
}
