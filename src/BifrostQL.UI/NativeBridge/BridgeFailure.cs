using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Utils;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>
    /// A bridge handler's failure as both transports report it: the scrubbed message, whether
    /// the caller caused it, and where in the statement the database says it went wrong.
    ///
    /// <para><see cref="ClientCaused"/> is true when the database answered the statement with
    /// an error (a syntax error, a missing table, a constraint), BifrostQL refused the request
    /// itself (a query-builder spec with no table), or the payload was malformed:
    /// the console's user typed it, so the HTTP bridge answers 400 and the log line is Debug.
    /// A database that could not be reached, a driver fault, or a bug in a handler stays a
    /// server fault (500, Error).</para>
    /// </summary>
    public sealed record BridgeFailure(string Message, bool ClientCaused, int? Position, int? Line, string? Summary = null)
    {
        /// <summary>The failure for <paramref name="ex"/>, its message scrubbed of secrets.</summary>
        public static BridgeFailure From(Exception ex)
        {
            var (clientCaused, position, line) = Classify(ex);
            return new BridgeFailure(ScrubbedMessage(ex), clientCaused, position, line, clientCaused ? Summarize(ex) : null);
        }

        /// <summary>
        /// One log line per failure. A statement the database refused is the console
        /// user's own error, logged at Debug so typing bad SQL does not fill the log with
        /// <c>fail</c> lines; anything else is a server fault, at Error. No exception object:
        /// the default formatter would call ex.ToString(), bypassing the scrubber and leaking
        /// driver text into the log. The message can quote the caller's SQL, so it is escaped.
        /// </summary>
        internal void Log(ILogger? logger, string request, Exception ex)
        {
            var from = BifrostQL.Server.Logging.LogText.Escape(request);
            var message = BifrostQL.Server.Logging.LogText.Escape(Message);
            if (ClientCaused)
                logger?.LogDebug("NativeBridge: handler for {Request} refused the request ({Type}): {Message}", from, ex.GetType().Name, message);
            else
                logger?.LogError("NativeBridge: handler for {Request} threw {Type}: {Message}", from, ex.GetType().Name, message);
        }

        /// <summary>
        /// The error envelope's payload: <c>{ message }</c>, plus <c>position</c> (1-based
        /// character index in the statement) and <c>line</c> (1-based line in the statement)
        /// where the database reported them, and <c>summary</c>, a plain sentence that leads the
        /// driver's text, when the kind of refusal is known.
        /// </summary>
        public object ToPayload()
        {
            var payload = new Dictionary<string, object>(4)
            {
                ["message"] = Message,
            }.WithOptional("position", Position).WithOptional("line", Line);
            if (Summary is not null)
                payload["summary"] = Summary;
            return payload;
        }

        /// <summary>The sentence for a write refused because the database is open read-only (SQLite <c>SQLITE_READONLY</c>).</summary>
        public const string ReadOnlySummary = "This database is open read-only, so it cannot be changed.";
        /// <summary>The sentence for a table or view the database does not have.</summary>
        public const string MissingTableSummary = "The database has no table or view by that name.";
        /// <summary>The sentence for a column the named table does not have.</summary>
        public const string MissingColumnSummary = "A column in the statement does not exist on its table.";
        /// <summary>The sentence for a statement the database could not parse.</summary>
        public const string SyntaxSummary = "The database could not read the statement. Check the SQL near the place it names.";

        /// <summary>
        /// A plain sentence for a statement the database refused, to lead its own text (R2-08):
        /// the console showed only "SQLite Error 8: 'attempt to write a readonly database'" or
        /// "42501: permission denied for table customers". The refusals the grid already words
        /// (permission, constraints, a value of the wrong type, a timeout) take the grid's sentence
        /// through <see cref="BifrostExecutionError.FromDatabaseException"/>; a missing table or
        /// column and a syntax error are read from each engine's own code. Null when the kind is
        /// not known: the driver's text is then all there is to say.
        /// </summary>
        internal static string? Summarize(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                switch (current)
                {
                    case SqliteException lite when lite.SqliteErrorCode == 8:
                        return ReadOnlySummary;
                    case PostgresException pg:
                        return pg.SqlState switch
                        {
                            "42P01" => MissingTableSummary,
                            "42703" => MissingColumnSummary,
                            "42601" => SyntaxSummary,
                            _ => Classified(current),
                        };
                    case SqlException sql:
                        return sql.Number switch
                        {
                            208 => MissingTableSummary,
                            207 => MissingColumnSummary,
                            102 or 156 => SyntaxSummary,
                            _ => Classified(current),
                        };
                    case MySqlException my:
                        return (int)my.ErrorCode switch
                        {
                            1146 => MissingTableSummary,
                            1054 => MissingColumnSummary,
                            1064 => SyntaxSummary,
                            _ => Classified(current),
                        };
                    // SQLite reports these under its generic SQLITE_ERROR code; only the text
                    // tells them apart.
                    case SqliteException lite when lite.SqliteErrorCode == 1:
                        return lite.Message.Contains("no such table", StringComparison.Ordinal) ? MissingTableSummary
                            : lite.Message.Contains("no such column", StringComparison.Ordinal) ? MissingColumnSummary
                            : lite.Message.Contains("syntax error", StringComparison.Ordinal) ? SyntaxSummary
                            : Classified(current);
                    case DbException:
                        return Classified(current);
                }
            }
            return null;
        }

        /// <summary>The grid's sentence for a refusal BifrostQL classifies, or null for one it does not.</summary>
        private static string? Classified(Exception ex)
        {
            if (ex is BifrostExecutionError)
                return null;
            var classified = BifrostExecutionError.FromDatabaseException(ex);
            return classified.ErrorCode is { } code && code != BifrostExecutionError.DatabaseErrorCode ? classified.Message : null;
        }

        private static (bool ClientCaused, int? Position, int? Line) Classify(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                switch (current)
                {
                    // The server parsed or ran the statement and refused it. POSITION is
                    // PostgreSQL's 1-based character index into the statement (0 when absent).
                    case PostgresException pg:
                        return (true, pg.Position > 0 ? pg.Position : null, null);
                    // Severity 11-16 is an error in the statement; 17 and up is a resource or
                    // fatal fault, and 0 is a client-side (connection) failure.
                    case SqlException sql when sql.Class is >= 11 and <= 16:
                        return (true, null, sql.LineNumber > 0 ? sql.LineNumber : null);
                    // MySQL server errors are numbered below 2000; 2000 and up are the client's
                    // own (cannot connect, lost connection).
                    case MySqlException my when (int)my.ErrorCode is > 0 and < 2000:
                        return (true, null, null);
                    // In-process: every SqliteException is the engine refusing the statement.
                    case SqliteException:
                        return (true, null, null);
                    case DbException:
                        return (false, null, null);
                    // BifrostQL's own refusal of the request (the query builder's "Query must
                    // include at least one table.", an unknown column): nothing failed under it.
                    // One that wraps a driver error is decided by that error, further down.
                    case BifrostExecutionError when current.InnerException is null:
                        return (true, null, null);
                    case ArgumentException or JsonException or FormatException:
                        return (true, null, null);
                }
            }
            return (false, null, null);
        }

        /// <summary>
        /// Joins the exception chain's messages and runs the whole thing through
        /// <see cref="SecretScrubber"/> so inner messages stay debuggable without leaking
        /// secrets (the scrubber runs last).
        /// </summary>
        private static string ScrubbedMessage(Exception ex)
        {
            var parts = new List<string>();
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (!string.IsNullOrEmpty(current.Message))
                    parts.Add(current.Message);
            }
            return SecretScrubber.Scrub(string.Join(" -> ", parts)) ?? string.Empty;
        }
    }

    internal static class PayloadExtensions
    {
        public static Dictionary<string, object> WithOptional(this Dictionary<string, object> payload, string key, int? value)
        {
            if (value is { } v)
                payload[key] = v;
            return payload;
        }
    }
}
