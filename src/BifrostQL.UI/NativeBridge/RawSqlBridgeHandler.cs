using System.Runtime.ExceptionServices;
using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Dba;
using BifrostQL.UI.Web;
using Microsoft.Extensions.Logging;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>
    /// Raw SQL grid execution — Photino-only channel. Runs arbitrary SQL against
    /// the currently active connection entirely in-process; results never traverse
    /// the localhost HTTP/GraphQL surface. This is a desktop database explorer, so
    /// full DML/DDL is intentionally permitted (no RawSqlValidator gate). The
    /// <see cref="ConnectionState"/> is kept in sync by <c>/api/vault/connect</c>
    /// and the quickstart self-bind path.
    ///
    /// <c>exec-sql-script</c> is the SQL editor's Run: its statements share one session
    /// (<see cref="SqlScriptRunner"/>) and it stops at the first error.
    /// Payload: { statements: [string], maxRows?: int, timeout?: int }
    /// Result:  { outcomes: [{ result | error, elapsedMs }], transaction: "none"|"rolledBack"|"unknown" }
    /// where <c>error</c> is <see cref="BridgeFailure.ToPayload"/>. A refused statement is an answer
    /// about the script, so the request itself succeeds.
    ///
    /// <c>exec-sql</c> is one statement and its own session.
    /// Payload: { sql: string, params?: {name:value}, maxRows?: int, timeout?: int }
    /// Result:  { columns: [{name,type}], rows: [[...]], rowsAffected, truncated }
    ///
    /// Errors (including driver exceptions that may embed the connection string)
    /// are scrubbed by <see cref="NativeBridgeHost"/> before reaching the renderer.
    /// </summary>
    public sealed class RawSqlBridgeHandler
    {
        private readonly ConnectionState _state;
        private readonly IDbaWorkloadSink? _workload;
        private readonly ILogger? _logger;

        /// <param name="workload">The Performance pane's recording sink: each statement is reported
        /// as the <c>console</c> source while a recording runs (one volatile read otherwise).</param>
        /// <param name="logger">Where a script's failed statement is logged, as the dispatcher logs a failed request.</param>
        public RawSqlBridgeHandler(ConnectionState state, IDbaWorkloadSink? workload = null, ILogger? logger = null)
        {
            _state = state;
            _workload = workload;
            _logger = logger;
        }

        public void Register(IBridgeRegistry bridge)
        {
            bridge.Register("exec-sql", ExecSqlAsync);
            bridge.Register("exec-sql-script", ExecSqlScriptAsync);
        }

        private async Task<object?> ExecSqlAsync(JsonElement payload, CancellationToken ct)
        {
            var active = _state.RequireActive();
            RequireObject(payload, "exec-sql");

            var sql = payload.TryGetProperty("sql", out var sqlEl) ? StatementText(sqlEl) : null;
            if (sql is null)
                throw new ArgumentException("sql is required");

            Dictionary<string, object?>? sqlParams = null;
            if (payload.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
            {
                sqlParams = new Dictionary<string, object?>();
                foreach (var prop in paramsEl.EnumerateObject())
                    sqlParams[prop.Name] = VisualQueryBridge.JsonValueToClr(prop.Value);
            }

            var script = await RunAsync(active, [sql], sqlParams, payload, ct);
            var outcome = script.Outcomes[0];
            if (outcome.Error is { } error)
                ExceptionDispatchInfo.Throw(error);
            return ToWire(outcome.Result!);
        }

        private async Task<object?> ExecSqlScriptAsync(JsonElement payload, CancellationToken ct)
        {
            var active = _state.RequireActive();
            RequireObject(payload, "exec-sql-script");

            var statements = payload.TryGetProperty("statements", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(StatementText).ToArray()
                : [];
            if (statements.Length == 0 || statements.Contains(null))
                throw new ArgumentException("statements must be a list of SQL statements, none of them empty");

            var script = await RunAsync(active, statements!, null, payload, ct);
            return new
            {
                outcomes = script.Outcomes.Select(o => ToWire(o)).ToArray(),
                transaction = JsonNamingPolicy.CamelCase.ConvertName(script.Transaction.ToString()),
            };
        }

        private Task<SqlScriptResult> RunAsync(ActiveConnection active, IReadOnlyList<string> statements,
            Dictionary<string, object?>? parameters, JsonElement payload, CancellationToken ct)
            => SqlScriptRunner.RunAsync(active, statements, parameters,
                PositiveInt(payload, "timeout") ?? RawSqlQueryResolver.DefaultTimeoutSeconds,
                PositiveInt(payload, "maxRows") ?? RawSqlQueryResolver.DefaultMaxRows,
                _workload, _logger, ct);

        private object ToWire(SqlScriptOutcome outcome)
        {
            var elapsedMs = (long)Math.Round(outcome.Elapsed.TotalMilliseconds);
            if (outcome.Error is not { } ex)
                return new { result = ToWire(outcome.Result!), elapsedMs };
            var failure = BridgeFailure.From(ex);
            failure.Log(_logger, "exec-sql-script", ex);
            return new { error = failure.ToPayload(), elapsedMs };
        }

        private static object ToWire(RawSqlResult result) => new
        {
            columns = result.Columns.Select(c => new { name = c.Name, type = c.Type }).ToArray(),
            rows = SqlResultCells.ToWire(result.Rows),
            rowsAffected = result.RowsAffected,
            truncated = result.Truncated
        };

        private static void RequireObject(JsonElement payload, string kind)
        {
            if (payload.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{kind} payload must be an object");
        }

        private static string? StatementText(JsonElement element)
            => element.ValueKind == JsonValueKind.String && element.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

        private static int? PositiveInt(JsonElement payload, string name)
            => payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value) && value > 0
                ? value
                : null;
    }
}
