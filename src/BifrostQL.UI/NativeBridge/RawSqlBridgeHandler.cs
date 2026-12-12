using System.Diagnostics;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Dba;
using BifrostQL.Dba.Recording;
using BifrostQL.Core.Resolvers;
using BifrostQL.UI.Web;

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

        /// <param name="workload">The Performance pane's recording sink: each statement is reported
        /// as the <c>console</c> source while a recording runs (one volatile read otherwise).</param>
        public RawSqlBridgeHandler(ConnectionState state, IDbaWorkloadSink? workload = null)
        {
            _state = state;
            _workload = workload;
        }

        public void Register(IBridgeRegistry bridge) => bridge.Register("exec-sql", ExecSqlAsync);

        private async Task<object?> ExecSqlAsync(JsonElement payload, CancellationToken ct)
        {
            var active = _state.RequireActive();

            if (payload.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("exec-sql payload must be an object");

            var sql = payload.TryGetProperty("sql", out var sqlEl) && sqlEl.ValueKind == JsonValueKind.String
                ? sqlEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(sql))
                throw new ArgumentException("sql is required");

            var maxRows = payload.TryGetProperty("maxRows", out var mrEl)
                && mrEl.ValueKind == JsonValueKind.Number && mrEl.TryGetInt32(out var mr) && mr > 0
                ? mr
                : RawSqlQueryResolver.DefaultMaxRows;

            var timeout = payload.TryGetProperty("timeout", out var toEl)
                && toEl.ValueKind == JsonValueKind.Number && toEl.TryGetInt32(out var to) && to > 0
                ? to
                : RawSqlQueryResolver.DefaultTimeoutSeconds;

            Dictionary<string, object?>? sqlParams = null;
            if (payload.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
            {
                sqlParams = new Dictionary<string, object?>();
                foreach (var prop in paramsEl.EnumerateObject())
                    sqlParams[prop.Name] = VisualQueryBridge.JsonValueToClr(prop.Value);
            }

            var factory = DbConnFactoryResolver.Create(active.ConnectionString, active.Provider);
            var started = Stopwatch.GetTimestamp();
            RawSqlResult result;
            try
            {
                result = await RawSqlExecutor.ExecuteAsync(factory, sql!, sqlParams, timeout, maxRows, ct);
            }
            catch (Exception) when (_workload is { IsRecording: true })
            {
                _workload.Report(new DbaWorkloadEvent("console", sql!, Stopwatch.GetElapsedTime(started), null, WorkloadReport.Failed));
                throw;
            }
            if (_workload is { IsRecording: true })
                _workload.Report(new DbaWorkloadEvent("console", sql!, Stopwatch.GetElapsedTime(started), WorkloadReport.Rows(result)));

            return new
            {
                columns = result.Columns.Select(c => new { name = c.Name, type = c.Type }).ToArray(),
                rows = SqlResultCells.ToWire(result.Rows),
                rowsAffected = result.RowsAffected,
                truncated = result.Truncated
            };
        }
    }
}
