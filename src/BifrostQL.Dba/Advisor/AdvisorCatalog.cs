using System.Data;
using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Advisor;

/// <summary>
/// Reads the tables, columns, indexes and column statistics the advisor and the index DDL need,
/// for the current database, one table or one schema (spec 2f). Every statement is constant text
/// with parameters; the scope arrives as a codec-checked node ref and is matched by catalog id
/// (SQL Server object_id, Postgres oid) or as a parameter value (MySQL/SQLite names). A ref that
/// no longer resolves is a <see cref="BifrostErrorSink.LookupMiss"/> whose wire text names nothing.
/// </summary>
public interface IAdvisorCatalog
{
    Task<IReadOnlyList<AdvisorTable>> TablesAsync(DbaSession session, DbConnection conn, DbaNodeRef? scope, CancellationToken ct);
}

internal static class AdvisorCatalogs
{
    public const string ObjectGoneMessage = "This object no longer exists. Refresh the tree.";

    /// <summary>The advisor's catalog reader for <paramref name="engine"/>.</summary>
    public static IAdvisorCatalog For(Core.Model.BifrostDbProvider engine) => engine switch
    {
        Core.Model.BifrostDbProvider.SqlServer => new SqlServerAdvisorCatalog(),
        Core.Model.BifrostDbProvider.PostgreSql => new PostgresAdvisorCatalog(),
        Core.Model.BifrostDbProvider.MySql => new MySqlAdvisorCatalog(),
        Core.Model.BifrostDbProvider.Sqlite => new SqliteAdvisorCatalog(),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "No advisor catalog for this engine."),
    };
    public const string OtherDatabaseMessage = "The advisor works on the database you are connected to. Connect to that database to analyze it.";

    /// <summary>The most tables one analysis reads (a cap+1 sentinel tells the caller it was cut).</summary>
    public const int MaxTables = 2000;

    public static BifrostExecutionError Gone(DbaNodeRef node) =>
        BifrostErrorSink.LookupMiss(ObjectGoneMessage, $"dba-advisor: {LogText.Escape(node.Kind)} {LogText.Escape(node.Id)} did not resolve.", "DbaIndexAdvisor");

    public static ArgumentException OtherDatabase() => new(OtherDatabaseMessage);

    public static DbParameter Param(DbCommand cmd, string name, object? value, DbType type)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = type;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
        return p;
    }

    public static long? Long(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

    public static double? Double(DbDataReader r, int i) =>
        r.IsDBNull(i) ? null : Convert.ToDouble(r.GetValue(i), CultureInfo.InvariantCulture);

    public static bool Bool(DbDataReader r, int i) =>
        !r.IsDBNull(i) && Convert.ToInt64(r.GetValue(i) is bool b ? (b ? 1 : 0) : r.GetValue(i), CultureInfo.InvariantCulture) != 0;

    public static string? Str(DbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);

    /// <summary>A typical stored width for a declared type, when the engine has no measured average.</summary>
    public static int TypicalBytes(string type, int? maxBytes)
    {
        var t = type.ToLowerInvariant();
        if (t.Contains("bigint") || t is "int8" || t.Contains("double") || t is "float8" || t.Contains("datetime") || t.Contains("timestamp") || t is "money")
            return 8;
        if (t is "int" or "integer" or "int4" or "real" or "float4" or "date" or "smallmoney" or "mediumint")
            return 4;
        if (t is "smallint" or "int2" or "year") return 2;
        if (t is "tinyint" or "bit" or "bool" or "boolean") return 1;
        if (t.Contains("uniqueidentifier") || t is "uuid") return 16;
        if (t.Contains("decimal") || t.Contains("numeric")) return 9;
        if (t.Contains("time")) return 5;
        if (maxBytes is > 0)
            return t.StartsWith("char", StringComparison.Ordinal) || t.StartsWith("nchar", StringComparison.Ordinal) || t.StartsWith("binary", StringComparison.Ordinal)
                ? maxBytes.Value
                : Math.Clamp(maxBytes.Value / 2 + 2, 4, 200);
        return 64;
    }
}
