using System.Data.Common;
using BifrostQL.Core.Model;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Tool.Commands;

/// <summary>
/// SQLite's driver creates the file it is asked to open, so a command that reads a database asks
/// here first: a mistyped path is a failed command, not a new empty database.
/// </summary>
internal static class SqliteDatabaseFile
{
    /// <summary>
    /// True when <paramref name="connectionString"/> names a SQLite database file that does not
    /// exist and does not ask for one to be created (<c>Mode=ReadWriteCreate</c>) or kept in
    /// memory. False for every other engine, and for a string that does not parse: opening it
    /// reports that.
    /// </summary>
    public static bool IsMissing(string connectionString)
    {
        try
        {
            if (DbConnFactoryResolver.DetectProvider(connectionString) != BifrostDbProvider.Sqlite)
                return false;

            // The typed builder answers ReadWriteCreate for a string that names no Mode, so
            // whether the string asked for creation is read from its own keywords.
            var named = new DbConnectionStringBuilder { ConnectionString = connectionString };
            var builder = new SqliteConnectionStringBuilder(connectionString);
            if (named.ContainsKey("Mode") && builder.Mode is SqliteOpenMode.Memory or SqliteOpenMode.ReadWriteCreate)
                return false;

            var path = builder.DataSource;
            if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                var query = path.IndexOf('?');
                var options = query < 0 ? "" : path[query..];
                if (options.Contains("mode=memory", StringComparison.OrdinalIgnoreCase)
                    || options.Contains("mode=rwc", StringComparison.OrdinalIgnoreCase))
                    return false;
                var name = query < 0 ? path : path[..query];
                path = name.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                    ? new Uri(name).LocalPath
                    : Uri.UnescapeDataString(name["file:".Length..]);
            }

            // Empty is SQLite's temporary database; |DataDirectory| is the driver's to expand.
            return path.Length > 0
                && !path.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith("|DataDirectory|", StringComparison.OrdinalIgnoreCase)
                && !File.Exists(path);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            return false;
        }
    }
}
