using System.Runtime.CompilerServices;
using MySqlConnector;

namespace BifrostQL.MySql;

/// <summary>
/// Reads a MySQL <c>DECIMAL</c> wider than .NET <see cref="decimal"/> (MySQL allows 65 digits)
/// exactly: MySqlConnector's <c>GetValue</c> throws for it, and <see cref="MySqlDecimal"/> keeps
/// the server's text. Registered with <see cref="Core.Resolvers.DbCell"/> when this assembly loads.
/// </summary>
internal static class MySqlExactNumbers
{
#pragma warning disable CA2255 // A library registering its provider's reader with Core is what the initializer is for.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => Core.Resolvers.DbCell.RegisterExactNumberReader(typeof(MySqlDataReader),
        (reader, ordinal) => ((MySqlDataReader)reader).GetMySqlDecimal(ordinal).ToString());
}
