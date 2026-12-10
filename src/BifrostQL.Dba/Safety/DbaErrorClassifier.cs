using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Dba.Safety;

/// <summary>
/// Maps an engine's "you may not" / "that is not installed" errors to a
/// <see cref="DbaUnavailable"/> (spec 3.2), so a missing permission greys one section instead of
/// failing the pane. Unmapped exceptions return false and propagate: the bridge turns them into a
/// scrubbed 500 and the caller logs them through <c>BifrostErrorSink.ServerFault</c>.
/// Cancellation is never mapped. The sentence never quotes the driver's text, which can name
/// objects and logins.
/// </summary>
public static class DbaErrorClassifier
{
    public const string PermissionSentence = "Your login does not have the permission this view needs.";
    public const string ExtensionSentence = "This view needs a server extension that is not installed.";
    public const string PreloadSentence = "pg_stat_statements is installed but not loaded by the server.";
    public const string PreloadRemedy = "Add pg_stat_statements to shared_preload_libraries, restart the server, then run CREATE EXTENSION pg_stat_statements;";
    public const string ViewServerStateRemedy = "GRANT VIEW SERVER STATE TO <your login>;";
    public const string TimeoutSentence = "The database did not answer in time. Try a narrower scope or a lighter mode.";
    public const string FeatureOffSentence = "This feature is turned off on the server.";

    public static bool TryUnavailable(Exception exception, BifrostDbProvider engine, string? feature, out DbaUnavailable unavailable)
    {
        unavailable = null!;
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is OperationCanceledException)
                return false;
            var mapped = ex switch
            {
                SqlException sql when engine == BifrostDbProvider.SqlServer => FromSqlServer(sql, feature),
                PostgresException pg when engine == BifrostDbProvider.PostgreSql => FromPostgres(pg, feature),
                NpgsqlException { InnerException: TimeoutException } when engine == BifrostDbProvider.PostgreSql =>
                    new DbaUnavailable(DbaReasonCode.Timeout, TimeoutSentence, null, feature),
                MySqlException my when engine == BifrostDbProvider.MySql => FromMySql(my, feature),
                _ => null,
            };
            if (mapped is not null)
            {
                unavailable = mapped;
                return true;
            }
        }
        return false;
    }

    private static DbaUnavailable? FromSqlServer(SqlException ex, string? feature) => ex.Number switch
    {
        300 => new DbaUnavailable(DbaReasonCode.Permission, PermissionSentence, ViewServerStateRemedy, feature),
        229 or 230 or 262 or 297 or 916 or 15247 => new DbaUnavailable(DbaReasonCode.Permission, PermissionSentence, null, feature),
        -2 => new DbaUnavailable(DbaReasonCode.Timeout, TimeoutSentence, null, feature),
        _ => null,
    };

    private static DbaUnavailable? FromPostgres(PostgresException ex, string? feature) => ex.SqlState switch
    {
        "42501" => new DbaUnavailable(DbaReasonCode.Permission, PermissionSentence, null, feature),
        "42883" => new DbaUnavailable(DbaReasonCode.ExtensionMissing, ExtensionSentence, null, feature),
        "55000" when ex.MessageText.Contains("shared_preload_libraries", StringComparison.Ordinal) =>
            new DbaUnavailable(DbaReasonCode.ExtensionMissing, PreloadSentence, PreloadRemedy, feature),
        "55000" => new DbaUnavailable(DbaReasonCode.FeatureOff, FeatureOffSentence, null, feature),
        "57014" => null, // query_canceled: a cancel, not a timeout we can word
        _ => null,
    };

    private static DbaUnavailable? FromMySql(MySqlException ex, string? feature) => (int)ex.ErrorCode switch
    {
        1044 or 1142 or 1143 or 1227 or 1370 => new DbaUnavailable(DbaReasonCode.Permission, PermissionSentence, null, feature),
        (int)MySqlErrorCode.CommandTimeoutExpired => new DbaUnavailable(DbaReasonCode.Timeout, TimeoutSentence, null, feature),
        _ => null,
    };
}
