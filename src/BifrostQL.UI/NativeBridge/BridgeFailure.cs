using System.Data.Common;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Utils;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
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
    public sealed record BridgeFailure(string Message, bool ClientCaused, int? Position, int? Line)
    {
        /// <summary>The failure for <paramref name="ex"/>, its message scrubbed of secrets.</summary>
        public static BridgeFailure From(Exception ex)
        {
            var (clientCaused, position, line) = Classify(ex);
            return new BridgeFailure(ScrubbedMessage(ex), clientCaused, position, line);
        }

        /// <summary>
        /// The error envelope's payload: <c>{ message }</c>, plus <c>position</c> (1-based
        /// character index in the statement) and <c>line</c> (1-based line in the statement)
        /// where the database reported them.
        /// </summary>
        public object ToPayload() => new Dictionary<string, object>(3)
        {
            ["message"] = Message,
        }.WithOptional("position", Position).WithOptional("line", Line);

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
