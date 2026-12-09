using BifrostQL.Core.Model;
using BifrostQL.Dba.Session;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The database a session's connection string opens, read through each driver's builder: the
/// database bifrostui's own statements run in, so the correlator can tell them apart from the
/// same text run elsewhere. Null when the string names none (the login's default database).
/// </summary>
internal static class DbaSessionDatabase
{
    public static string? Of(DbaSession session)
    {
        try
        {
            var name = session.Engine switch
            {
                BifrostDbProvider.SqlServer => new SqlConnectionStringBuilder(session.ConnectionString).InitialCatalog,
                BifrostDbProvider.PostgreSql => new NpgsqlConnectionStringBuilder(session.ConnectionString).Database,
                BifrostDbProvider.MySql => new MySqlConnectionStringBuilder(session.ConnectionString).Database,
                _ => "main",
            };
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
