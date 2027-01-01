using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Hooks
{
    /// <summary>The hooks cannot reach their database now; answered 503, detail logged.</summary>
    internal sealed class HookUnavailableException : Exception
    {
        public HookUnavailableException(string reason, Exception? inner = null) : base(reason, inner) { }
    }

    /// <summary>What the startup check found about the database objects the hooks name.</summary>
    internal sealed class HookSchemaReport
    {
        /// <summary>Why the inbox table cannot be used, or null when it can (or none is configured).</summary>
        public string? InboxProblem { get; init; }

        /// <summary>The inbox table as the database names it (quoted where needed).</summary>
        public string? InboxSql { get; init; }

        /// <summary>Whether the inbox table has the optional <c>headers</c> column.</summary>
        public bool InboxHasHeaders { get; init; }

        /// <summary>Per function route: why it cannot run (null when it can) and the names to call.</summary>
        public Dictionary<string, (string? Problem, string? FunctionSql, string? ResumeSql)> Functions { get; }
            = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The routes whose call asked to wait without a resume function to call: a later call looks again.</summary>
        public ConcurrentDictionary<string, bool> ResumeMissed { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Whether the check left <paramref name="route"/> unable to run (null: any route), so that
        /// a later call checks again and finds an object created since.
        /// </summary>
        public bool NeedsRecheck(HookRoute? route)
        {
            if (route is null)
                return InboxProblem is not null || Functions.Values.Any(f => f.Problem is not null);
            if (route.Handler == HookHandlerKind.Inbox)
                return InboxProblem is not null;
            var (problem, _, resumeSql) = Functions[route.Name];
            return problem is not null || (resumeSql is null && ResumeMissed.ContainsKey(route.Name));
        }
    }

    /// <summary>
    /// The hooks' only door to the database: finds the endpoint's connection, checks per
    /// connection factory that the inbox table and each route's functions exist with the shapes the
    /// hooks call (PostgreSQL catalog: <c>to_regclass</c>, <c>to_regprocedure</c>), and runs the
    /// inbox insert and the function calls. A route that passed the check is not checked again. One
    /// that did not, or a check that could not run, is checked again by a later call, at most once
    /// per <see cref="RecheckInterval"/> and one check at a time however many calls arrive (an
    /// anonymous caller can raise them at will); until a check passes the route is refused.
    /// <para>Every call runs in its own transaction as the system (no user context, no tenant
    /// filter, no policy: the hooks write only through the inbox table and the functions the
    /// configuration names), with the transaction-local setting <c>bifrost.hook</c> set to the
    /// route's name so a trigger can tell where a write came from.
    /// Every value is bound as a parameter; the only names in SQL text are the ones the catalog
    /// returned for the configured, validated identifiers.</para>
    /// </summary>
    internal sealed class HookDatabase
    {
        private readonly HookSettings _settings;
        private readonly PathCache<Inputs> _endpoints;
        private readonly ILogger? _logger;
        private readonly TimeProvider _time;
        private readonly ConditionalWeakTable<IDbConnFactory, SchemaCheck> _checks = new();

        /// <summary>The shortest time from the start of one check to the start of the next.</summary>
        internal static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(1);

        public HookDatabase(HookSettings settings, PathCache<Inputs> endpoints, ILogger? logger, TimeProvider? time = null)
        {
            _time = time ?? TimeProvider.System;
            _settings = settings;
            _endpoints = endpoints;
            _logger = logger;
        }

        /// <summary>The endpoint's connection factory and its schema report, for every route.</summary>
        public Task<(IDbConnFactory Factory, HookSchemaReport Report)> ResolveAsync(CancellationToken cancellationToken)
            => ResolveAsync(null, cancellationToken);

        /// <summary>The endpoint's connection factory and its schema report, as far as <paramref name="route"/> needs it.</summary>
        public async Task<(IDbConnFactory Factory, HookSchemaReport Report)> ResolveAsync(HookRoute? route, CancellationToken cancellationToken)
        {
            var path = _settings.Endpoint?.ToLowerInvariant();
            if (path is null)
            {
                if (_endpoints.Count != 1)
                    throw new HookUnavailableException(
                        $"{_endpoints.Count} GraphQL endpoints are registered; set Hooks:Endpoint to the one whose database the hooks use.");
                path = _endpoints.Paths[0];
            }
            else if (!_endpoints.HasPath(path))
            {
                throw new HookUnavailableException($"Hooks:Endpoint '{_settings.Endpoint}' is not a registered GraphQL endpoint.");
            }

            Inputs inputs;
            try
            {
                inputs = await _endpoints.GetValueAsync(path).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new HookUnavailableException("The endpoint's model did not load.", ex);
            }
            if (!inputs.TryGetValue("connFactory", out var f) || f is not IDbConnFactory factory)
                throw new HookUnavailableException("The endpoint has no connection factory.");
            if (factory.NotificationListener is null)
                throw new HookUnavailableException(
                    "Inbound hooks need PostgreSQL (jsonb and LISTEN/NOTIFY); this endpoint's database is not PostgreSQL.");

            try
            {
                return (factory, await ReportAsync(factory, route).WaitAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new HookUnavailableException("The hooks' database objects could not be checked.", ex);
            }
        }

        // One factory's checks: the one started last, when, and the last one that ran to its end.
        private sealed class SchemaCheck
        {
            public Task<HookSchemaReport>? Task;
            public long StartedAt;
            public HookSchemaReport? Report;
        }

        private Task<HookSchemaReport> ReportAsync(IDbConnFactory factory, HookRoute? route)
        {
            var check = _checks.GetOrCreateValue(factory);
            lock (check)
            {
                // A route that passed never waits for another route's new check, nor fails with it.
                if (check.Report is { } report && !report.NeedsRecheck(route))
                    return Task.FromResult(report);
                if (check.Task is { } last
                    && (!last.IsCompleted || _time.GetElapsedTime(check.StartedAt) < RecheckInterval))
                    return last;
                check.StartedAt = _time.GetTimestamp();
                return check.Task = Task.Run(async () =>
                {
                    var found = await CheckAsync(factory, check.Report).ConfigureAwait(false);
                    lock (check)
                        check.Report = found;
                    return found;
                });
            }
        }

        // Logs a problem when it is first found, not again at each check that finds it unchanged.
        private async Task<HookSchemaReport> CheckAsync(IDbConnFactory factory, HookSchemaReport? previous)
        {
            await using var conn = await WriteConnection.OpenAsync(factory, CancellationToken.None).ConfigureAwait(false);

            string? inboxProblem = null, inboxSql = null;
            var hasHeaders = false;
            if (_settings.InboxTable is { } table)
                (inboxProblem, inboxSql, hasHeaders) = await CheckInboxAsync(conn, table).ConfigureAwait(false);

            var report = new HookSchemaReport { InboxProblem = inboxProblem, InboxSql = inboxSql, InboxHasHeaders = hasHeaders };
            if (inboxProblem is not null && inboxProblem != previous?.InboxProblem)
                _logger?.LogError("Inbound hooks: the inbox table {Table} cannot be used: {Problem} Inbox routes answer 503 until it is fixed.",
                    _settings.InboxTable, inboxProblem);

            foreach (var route in _settings.Routes.Where(r => r.Handler == HookHandlerKind.Function))
            {
                var (fnSql, fnReturns) = await FindFunctionAsync(conn, route.Function!, "text, jsonb, text, jsonb").ConfigureAwait(false);
                string? problem = null;
                if (fnSql is null)
                    problem = $"the function {route.Function}(key text, headers jsonb, body text, caller jsonb) does not exist.";
                else if (fnReturns is not ("jsonb" or "json"))
                    problem = $"the function {route.Function} returns {fnReturns}, not jsonb.";

                var (resumeSql, resumeReturns) = await FindFunctionAsync(conn, route.ResumeFunction!, "text, jsonb").ConfigureAwait(false);
                if (resumeSql is null && route.ResumeFunctionDeclared)
                    problem ??= $"the resume function {route.ResumeFunction}(key text, context jsonb) does not exist.";
                else if (resumeSql is not null && resumeReturns is not ("jsonb" or "json"))
                    problem ??= $"the resume function {route.ResumeFunction} returns {resumeReturns}, not jsonb.";

                if (problem is not null && (previous is null || previous.Functions[route.Name].Problem != problem))
                    _logger?.LogError("Inbound hooks: route '{Route}' cannot run: {Problem} It answers 503 until it is fixed.",
                        route.Name, problem);
                report.Functions[route.Name] = (problem, fnSql, resumeSql);
            }
            return report;
        }

        private static async Task<(string? Problem, string? Sql, bool HasHeaders)> CheckInboxAsync(DbConnection conn, string table)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT to_regclass(@t)::text,
                       (SELECT json_object_agg(a.attname, format_type(a.atttypid, a.atttypmod))::text
                          FROM pg_attribute a
                         WHERE a.attrelid = to_regclass(@t) AND a.attnum > 0 AND NOT a.attisdropped),
                       EXISTS (SELECT 1 FROM pg_index i
                                WHERE i.indrelid = to_regclass(@t) AND i.indisunique AND i.indpred IS NULL
                                  AND i.indnatts = 2
                                  AND (SELECT array_agg(a.attname::text ORDER BY a.attname::text)
                                         FROM pg_attribute a
                                        WHERE a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey::int2[]))
                                      = ARRAY['delivery_id', 'source'])
                """;
            AddParameter(cmd, "t", table);
            await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            await reader.ReadAsync().ConfigureAwait(false);
            if (reader.IsDBNull(0))
                return ("the table does not exist.", null, false);
            var sql = reader.GetString(0);
            var columns = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(1))
                ?? new Dictionary<string, string>();
            var unique = reader.GetBoolean(2);

            var problems = new List<string>();
            Expect(columns, "source", problems, IsText);
            Expect(columns, "received_at", problems, t => t == "timestamp with time zone");
            Expect(columns, "delivery_id", problems, IsText);
            Expect(columns, "payload", problems, t => t is "jsonb" or "json");
            Expect(columns, "processed_at", problems, t => t == "timestamp with time zone");
            Expect(columns, "error", problems, IsText);
            var hasHeaders = columns.TryGetValue("headers", out var headersType);
            if (hasHeaders && headersType is not ("jsonb" or "json"))
                problems.Add($"the optional headers column is {headersType}, not jsonb");
            if (!unique)
                problems.Add("it needs a unique constraint on (source, delivery_id)");
            return (problems.Count == 0 ? null : string.Join("; ", problems) + ".", sql, hasHeaders);

            static bool IsText(string type) => type is "text" or "citext" || type.StartsWith("character varying", StringComparison.Ordinal);
        }

        private static void Expect(Dictionary<string, string> columns, string name, List<string> problems, Func<string, bool> ok)
        {
            if (!columns.TryGetValue(name, out var type))
                problems.Add($"it has no {name} column");
            else if (!ok(type))
                problems.Add($"its {name} column is {type}");
        }

        private static async Task<(string? Sql, string? Returns)> FindFunctionAsync(DbConnection conn, string name, string arguments)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT p.oid::regproc::text, format_type(p.prorettype, NULL)
                  FROM pg_proc p
                 WHERE p.oid = to_regprocedure(@sig)
                """;
            AddParameter(cmd, "sig", $"{name}({arguments})");
            await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            if (!await reader.ReadAsync().ConfigureAwait(false))
                return (null, null);
            return (reader.GetString(0), reader.GetString(1));
        }

        /// <summary>
        /// Inserts one inbox row in its own transaction. False when the row was already there (a
        /// provider's retry of the same delivery id): the caller answers 200 either way.
        /// </summary>
        public async Task<bool> InsertInboxAsync(
            IDbConnFactory factory, HookSchemaReport report, HookRoute route, string? deliveryId,
            string payload, bool payloadIsJson, string? headersJson, CancellationToken cancellationToken)
        {
            var (conn, tx) = await WriteConnection.BeginAsync(factory, cancellationToken).ConfigureAwait(false);
            await using var closing = conn;
            await using var ending = tx;
            await MarkHookAsync(conn, tx, route, cancellationToken).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            var payloadSql = payloadIsJson ? "CAST(@payload AS jsonb)" : "to_jsonb(CAST(@payload AS text))";
            var headerColumn = report.InboxHasHeaders ? ", headers" : string.Empty;
            var headerValue = report.InboxHasHeaders ? ", CAST(@headers AS jsonb)" : string.Empty;
            cmd.CommandText =
                $"INSERT INTO {report.InboxSql} (source, received_at, delivery_id, payload{headerColumn}) " +
                $"VALUES (@source, now(), @delivery, {payloadSql}{headerValue}) ON CONFLICT DO NOTHING";
            AddParameter(cmd, "source", route.Source);
            AddParameter(cmd, "delivery", deliveryId);
            AddParameter(cmd, "payload", payload);
            if (report.InboxHasHeaders)
                AddParameter(cmd, "headers", headersJson);
            var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return rows > 0;
        }

        /// <summary>
        /// Opens a transaction, marks it with the route, and calls the route's function. The caller
        /// commits or rolls back the returned call (so a waiter can be registered before commit).
        /// </summary>
        public async Task<HookFunctionCall> CallFunctionAsync(
            IDbConnFactory factory, string functionSql, HookRoute route, string? key, string headersJson,
            string body, string? callerJson, CancellationToken cancellationToken)
        {
            var (conn, tx) = await WriteConnection.BeginAsync(factory, cancellationToken).ConfigureAwait(false);
            try
            {
                await MarkHookAsync(conn, tx, route, cancellationToken).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    $"SELECT CAST({functionSql}(@key, CAST(@headers AS jsonb), @body, CAST(@caller AS jsonb)) AS text)";
                AddParameter(cmd, "key", key);
                AddParameter(cmd, "headers", headersJson);
                AddParameter(cmd, "body", body);
                AddParameter(cmd, "caller", callerJson);
                var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return new HookFunctionCall(conn, tx, result as string);
            }
            catch
            {
                await tx.DisposeAsync().ConfigureAwait(false);
                await conn.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>Calls the route's resume function in its own committed transaction.</summary>
        public async Task<string?> ResumeAsync(
            IDbConnFactory factory, string resumeSql, HookRoute route, string key, string contextJson,
            CancellationToken cancellationToken)
        {
            var (conn, tx) = await WriteConnection.BeginAsync(factory, cancellationToken).ConfigureAwait(false);
            await using var closing = conn;
            await using var ending = tx;
            await MarkHookAsync(conn, tx, route, cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT CAST({resumeSql}(@key, CAST(@context AS jsonb)) AS text)";
            AddParameter(cmd, "key", key);
            AddParameter(cmd, "context", contextJson);
            var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result as string;
        }

        // bifrost.hook = <route name> for this transaction only (set_config's third argument).
        private static async Task MarkHookAsync(DbConnection conn, DbTransaction tx, HookRoute route, CancellationToken cancellationToken)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT set_config('bifrost.hook', @hook, true)";
            AddParameter(cmd, "hook", route.Name);
            await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }

        private static void AddParameter(DbCommand cmd, string name, string? value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.DbType = DbType.String;
            p.Value = (object?)value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
    }

    /// <summary>A function call's open transaction and its result. Commit or dispose it.</summary>
    internal sealed class HookFunctionCall : IAsyncDisposable
    {
        private readonly DbConnection _connection;
        private readonly DbTransaction _transaction;

        internal HookFunctionCall(DbConnection connection, DbTransaction transaction, string? result)
        {
            _connection = connection;
            _transaction = transaction;
            Result = result;
        }

        /// <summary>The function's <c>jsonb</c> result as text, or null.</summary>
        public string? Result { get; }

        public Task CommitAsync(CancellationToken cancellationToken) => _transaction.CommitAsync(cancellationToken);

        /// <summary>Rolls back unless committed, and closes the connection.</summary>
        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
