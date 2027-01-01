using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using BifrostQL.Core.Resolvers;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Pgwire
{
    /// <summary>
    /// Per-connection driver for the PostgreSQL EXTENDED query protocol
    /// (Parse/Bind/Describe/Execute/Sync/Close), the path prepared-statement drivers use.
    /// Owns this connection's named + unnamed prepared-statement and portal maps and the
    /// "skip until Sync" recovery state the protocol mandates after an error.
    ///
    /// <para>It reuses the slice 1-4 seams verbatim: the SAME <see cref="IPgQueryTranslator"/>
    /// (so <c>$N</c> placeholders bind as DATA through <c>TableFilter.FromObject</c>, never
    /// concatenated, and the security transformer pipeline stays unskippable), the SAME
    /// <see cref="IPgCatalogResponder"/> for prepared catalog/introspection queries, and the
    /// SAME text encoders. A query-phase error is sanitized identically to the simple path
    /// (<see cref="PgQueryError"/>) and, per the extended protocol, all further messages are
    /// ignored until the client's Sync, which then answers ReadyForQuery.</para>
    ///
    /// <para><b>Format-code scope (explicit).</b> Parameter and result values are TEXT format
    /// only — the format every generic prepared-statement driver defaults to. A BINARY
    /// parameter or result format code in Bind is rejected honestly with a clean
    /// feature_not_supported ErrorResponse (then skip-until-Sync), never silently
    /// misinterpreted. Binary format is a documented follow-up.</para>
    /// </summary>
    internal sealed class PgExtendedQueryProcessor
    {
        private readonly Stream _stream;
        private readonly IDictionary<string, object?> _userContext;
        private readonly IQueryIntentExecutor _executor;
        private readonly IPgQueryTranslator _translator;
        private readonly IPgCatalogResponder? _catalog;
        private readonly string? _endpoint;
        private readonly PgCancellationRegistration _cancellation;
        private readonly CancellationToken _connectionToken;
        private readonly ILogger _logger;
        private readonly int _maxStatements;
        private readonly int _maxPortals;
        private readonly long _maxStatementBytes;
        private readonly long _maxPortalBytes;

        /// <summary>UTF-8 bytes of SQL text held by NAMED prepared statements.</summary>
        private long _statementBytes;

        /// <summary>
        /// Bytes held by open portals: the received Bind parameter bytes, the SQL text of the
        /// statement a portal pins (it outlives a re-Parse or Close('S')), and the encoded DataRows suspended portals
        /// retain for row-limited resume. One budget, so no shape of portal state is free.
        /// </summary>
        private long _portalBytes;

        private readonly Dictionary<string, PgPreparedStatement> _statements = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PgPortal> _portals = new(StringComparer.Ordinal);

        /// <summary>
        /// True after an error inside an extended sequence: every message except Sync (and
        /// the caller-handled Terminate) is discarded until the client re-synchronizes.
        /// </summary>
        public bool IsSkipping { get; private set; }

        public PgExtendedQueryProcessor(
            Stream stream,
            IDictionary<string, object?> userContext,
            IQueryIntentExecutor executor,
            IPgQueryTranslator translator,
            IPgCatalogResponder? catalog,
            string? endpoint,
            PgCancellationRegistration cancellation,
            CancellationToken connectionToken,
            ILogger logger,
            int maxStatements,
            int maxPortals,
            long maxStatementBytes,
            long maxPortalBytes)
        {
            _maxStatements = maxStatements;
            _maxPortals = maxPortals;
            _maxStatementBytes = maxStatementBytes;
            _maxPortalBytes = maxPortalBytes;
            _stream = stream;
            _userContext = userContext;
            _executor = executor;
            _translator = translator;
            _catalog = catalog;
            _endpoint = endpoint;
            _cancellation = cancellation;
            _connectionToken = connectionToken;
            _logger = logger;
        }

        /// <summary>
        /// Dispatches one extended-protocol frontend message. While skipping, only Sync is
        /// honored (it re-synchronizes); all else is dropped. Connection-lifecycle faults
        /// (IO/framing/connection cancellation) propagate to the outer handler; query-phase
        /// errors are turned into ErrorResponse + skip-until-Sync here.
        /// </summary>
        public async Task HandleAsync(PgFrontendMessage message, CancellationToken ct)
        {
            if (IsSkipping && message.Type != PgWireProtocol.SyncMessage)
                return; // discard until Sync

            switch (message.Type)
            {
                case PgWireProtocol.ParseMessage: await HandleParseAsync(message.Body, ct); break;
                case PgWireProtocol.BindMessage: await HandleBindAsync(message.Body, ct); break;
                case PgWireProtocol.DescribeMessage: await HandleDescribeAsync(message.Body, ct); break;
                case PgWireProtocol.ExecuteMessage: await HandleExecuteAsync(message.Body, ct); break;
                case PgWireProtocol.CloseMessage: await HandleCloseAsync(message.Body, ct); break;
                case PgWireProtocol.SyncMessage: await HandleSyncAsync(ct); break;
                case PgWireProtocol.FlushMessage: /* every frame is already flushed */ break;
                default:
                    await FailAsync(PgWireProtocol.SqlStateProtocolViolation,
                        $"unexpected extended-protocol message '{(char)message.Type}'.", ct);
                    break;
            }
        }

        // ---- Parse (P) -------------------------------------------------------

        private async Task HandleParseAsync(byte[] body, CancellationToken ct)
        {
            var reader = new Reader(body);
            var statementName = reader.ReadCString();
            var sql = reader.ReadCString();
            var paramCount = reader.ReadInt16();
            // Grow incrementally rather than `new int[paramCount]`: paramCount is an
            // attacker-controlled 2-byte prefix, so pre-allocating from it lets a ~6-byte Parse
            // force a 128 KiB array before a single OID is read (invariant 6's
            // allocation-amplification half). A truncated stream now only ever materializes the
            // OIDs that actually arrived.
            var paramOids = new List<int>();
            for (var i = 0; i < paramCount; i++) paramOids.Add(reader.ReadInt32());

            // Per-session prepared-statement cap. A NAMED statement is retained for the life of
            // the connection, so an uncapped map lets ONE peer grow server memory without bound
            // by Parsing fresh names. The unnamed statement always REPLACES, so it is exempt and
            // must stay usable even at the cap. Rejecting is preferable to evicting: a client
            // still holds the name of anything we would evict.
            if (statementName.Length > 0
                && !_statements.ContainsKey(statementName)
                && NamedCount(_statements) >= _maxStatements)
            {
                await FailAsync(PgWireProtocol.SqlStateSessionLimitExceeded,
                    $"too many prepared statements for this session (maximum {_maxStatements}); close some with Close('S').", ct);
                return;
            }

            // Per-session statement budget. The count cap alone admitted 200 statements of up to a
            // frame each (~200 MiB per connection); this bounds what the named map retains. The
            // charge is what the statement HOLDS, not its UTF-8 length: the UTF-16 text, its cached
            // subset parse (parsed here, once, so the size is known; a parse failure is cached and
            // reported where it always was) and the parameter-type OIDs (PgRetainedSize). The
            // unnamed statement replaces and stays exempt, bounded by the frame cap.
            var pgSql = new PgSql(sql);
            var retainedBytes = PgRetainedSize.Of(pgSql) + PgRetainedSize.Oids(paramOids.Count);
            var sqlBytes = statementName.Length > 0 ? retainedBytes : 0;
            var replacedBytes = statementName.Length > 0 && _statements.TryGetValue(statementName, out var replaced)
                ? replaced.SqlBytes : 0;
            if (_statementBytes - replacedBytes + sqlBytes > _maxStatementBytes)
            {
                await FailAsync(PgWireProtocol.SqlStateSessionLimitExceeded,
                    $"prepared statements for this session would retain more than {_maxStatementBytes} bytes; close some with Close('S').", ct);
                return;
            }

            _statementBytes += sqlBytes - replacedBytes;
            _statements[statementName] = new PgPreparedStatement(pgSql, paramOids.ToArray(), sqlBytes, retainedBytes);
            // A prepared statement replaces the destination name; any portal built from the
            // prior version is implicitly invalidated by a fresh Bind, so nothing else to do.
            await SendEmptyAsync(PgWireProtocol.ParseComplete, ct);
        }

        // ---- Bind (B) --------------------------------------------------------

        private async Task HandleBindAsync(byte[] body, CancellationToken ct)
        {
            var reader = new Reader(body);
            var portalName = reader.ReadCString();
            var statementName = reader.ReadCString();

            if (!_statements.TryGetValue(statementName, out var statement))
            {
                await FailAsync(PgWireProtocol.SqlStateInvalidSqlStatementName,
                    $"prepared statement \"{statementName}\" does not exist.", ct);
                return;
            }

            // Per-session portal cap, checked before any parameter is decoded. A named portal is
            // retained for the life of the connection AND caches its materialized result rows for
            // row-limited Execute resume, so an uncapped portal map is bounded by result-set size,
            // not statement text. The unnamed portal always replaces and is exempt.
            if (portalName.Length > 0 && !_portals.ContainsKey(portalName) && NamedCount(_portals) >= _maxPortals)
            {
                await FailAsync(PgWireProtocol.SqlStateSessionLimitExceeded,
                    $"too many portals for this session (maximum {_maxPortals}); close some with Close('P').", ct);
                return;
            }

            // Parameter format codes: 0 = none (all text), 1 = one code for all, N = per value.
            // Both collections grow incrementally: the counts are attacker-controlled 2-byte
            // prefixes, and a Bind failure only enters skip-until-Sync (the session SURVIVES), so
            // pre-allocating from them would let a client repeat a tiny message forever to churn
            // hundreds of KiB per Bind (invariant 6, allocation amplification).
            var formatCodeCount = reader.ReadInt16();
            var paramFormats = new List<short>();
            for (var i = 0; i < formatCodeCount; i++) paramFormats.Add(reader.ReadInt16());

            var valueCount = reader.ReadInt16();

            // The format-code count must be 0 (all text), 1 (one code for all values), or exactly
            // the value count (per-value codes) — ResolveFormat's per-value branch indexes
            // formatCodes[index], so any other count throws ArgumentOutOfRangeException OUTSIDE the
            // decode try below, escaping the query loop and the connection handler's catch filter
            // and dropping the connection with no ErrorResponse (finding M15, invariants 1/5).
            // Refuse honestly and enter skip-until-Sync so the session survives.
            if (formatCodeCount is not 0 and not 1 && formatCodeCount != valueCount)
            {
                await FailAsync(PgWireProtocol.SqlStateProtocolViolation,
                    "parameter format code count must be 0, 1, or match the parameter count.", ct);
                return;
            }

            var values = new List<object?>();
            long parameterBytes = 0;
            for (var i = 0; i < valueCount; i++)
            {
                values.Add(null); // slot for this parameter; overwritten below unless SQL NULL

                var format = ResolveFormat(paramFormats, i);
                if (format != PgWireProtocol.FormatText)
                {
                    await FailAsync(PgWireProtocol.SqlStateFeatureNotSupported,
                        "binary parameter format is not supported; use text format.", ct);
                    return;
                }
                var length = reader.ReadInt32();
                if (length == PgWireProtocol.NullValueLength) { values[i] = null; continue; }
                var raw = reader.ReadBytes(length);
                parameterBytes += raw.Length;
                var oid = i < statement.ParameterTypeOids.Length ? statement.ParameterTypeOids[i] : 0;
                try
                {
                    values[i] = DecodeTextParameter(oid, raw);
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
                {
                    // A malformed (FormatException/ArgumentException) or out-of-range
                    // (OverflowException from long/decimal/double.Parse) text value for the
                    // declared numeric/typed OID is a client fault, not a server fault: emit a
                    // clean bind ErrorResponse and enter skip-until-Sync so the SESSION SURVIVES.
                    // The raw value + exception detail stay server-side only (invariant 3).
                    // The code is the one PostgreSQL answers a bad Bind value with: 22003 for a
                    // number out of range, 22P02 for text the type cannot read. Not 08P01: the
                    // frame is well formed, and Npgsql breaks the connection on 08P01 after
                    // startup although this session survives.
                    _logger.LogWarning(ex, "pgwire extended bind: parameter ${Param} text value invalid for its declared type.", i + 1);
                    await FailAsync(
                        ex is OverflowException ? PgWireProtocol.SqlStateNumericValueOutOfRange : PgWireProtocol.SqlStateInvalidTextRepresentation,
                        $"parameter ${i + 1} text value is not valid for its declared type.", ct);
                    return;
                }
            }

            // Result format codes: reject binary; text-only results in this slice.
            var resultFormatCount = reader.ReadInt16();
            for (var i = 0; i < resultFormatCount; i++)
            {
                if (reader.ReadInt16() != PgWireProtocol.FormatText)
                {
                    await FailAsync(PgWireProtocol.SqlStateFeatureNotSupported,
                        "binary result format is not supported; request text format.", ct);
                    return;
                }
            }

            // Per-session portal byte budget. A portal holds its received parameter bytes until
            // Close('P') or the end of the implicit transaction, and it keeps its statement's text
            // alive after a re-Parse or Close('S') drops the statement from the map (the unnamed
            // statement is replaced by every Parse("")). Counting only suspended result rows let
            // Bind p1..pN with 1 MiB values, or a fresh 1 MiB statement per portal, pin hundreds
            // of MiB per session with no Sync. The text is charged per portal because which
            // statements a later Parse will orphan is unknown at Bind.
            var boundBytes = parameterBytes + statement.RetainedBytes;
            var replacedPortalBytes = _portals.TryGetValue(portalName, out var replacedPortal)
                ? replacedPortal.BoundBytes + replacedPortal.RetainedBytes + replacedPortal.ResolvedBytes : 0;
            if (_portalBytes - replacedPortalBytes + boundBytes > _maxPortalBytes)
            {
                await FailAsync(PgWireProtocol.SqlStateSessionLimitExceeded,
                    $"bound portals for this session would retain more than {_maxPortalBytes} bytes of parameters and SQL; "
                    + "close portals with Close('P') or end the batch with Sync.", ct);
                return;
            }

            ClosePortal(portalName);
            _portals[portalName] = new PgPortal(statement, values.ToArray()) { BoundBytes = boundBytes };
            _portalBytes += boundBytes;
            await SendEmptyAsync(PgWireProtocol.BindComplete, ct);
        }

        // ---- Describe (D) ----------------------------------------------------

        private async Task HandleDescribeAsync(byte[] body, CancellationToken ct)
        {
            var reader = new Reader(body);
            var target = reader.ReadByte();
            var name = reader.ReadCString();

            if (target == PgWireProtocol.DescribeStatement)
            {
                if (!_statements.TryGetValue(name, out var statement))
                {
                    await FailAsync(PgWireProtocol.SqlStateInvalidSqlStatementName,
                        $"prepared statement \"{name}\" does not exist.", ct);
                    return;
                }
                await DescribeStatementAsync(statement, ct);
            }
            else if (target == PgWireProtocol.DescribePortal)
            {
                if (!_portals.TryGetValue(name, out var portal))
                {
                    await FailAsync(PgWireProtocol.SqlStateInvalidSqlStatementName,
                        $"portal \"{name}\" does not exist.", ct);
                    return;
                }
                await DescribePortalAsync(portal, ct);
            }
            else
            {
                await FailAsync(PgWireProtocol.SqlStateProtocolViolation,
                    $"invalid Describe target '{(char)target}'.", ct);
            }
        }

        private async Task DescribeStatementAsync(PgPreparedStatement statement, CancellationToken ct)
        {
            IReadOnlyList<PgResultColumn> columns = Array.Empty<PgResultColumn>();
            var placeholderCount = 0;
            try
            {
                // Consult the catalog responder FIRST, exactly as the Execute path does through
                // ResolvePortalAsync. Describing a statement used to go straight to the
                // translator, so the SAME SQL yielded a clean row description from Execute and a
                // syntax error from Describe — and psql/JDBC/ODBC all Describe a statement before
                // executing it, so every catalog query issued through the extended protocol
                // failed. This is invariant 10's "same condition, same answer across op classes"
                // applied inside one adapter: one seam, consulted in the same order everywhere.
                // A catalog query takes no bind parameters, matching the portal path's guard.
                var response = _catalog is null || statement.Sql.IsEmpty || HasPlaceholders(statement)
                    ? null
                    : await _catalog.TryRespondAsync(_executor, statement.Sql, _userContext, _endpoint, ct);
                if (response is not null)
                {
                    columns = response.Columns;
                }
                else if (!statement.Sql.IsEmpty)
                {
                    var plan = await _translator.TranslateAsync(
                        _executor, statement.Sql, parameters: null, _userContext, _endpoint, ct);
                    columns = plan.Columns;
                    placeholderCount = plan.ParameterCount;
                }
            }
            catch (Exception ex) when (IsQueryPhaseFault(ex))
            {
                await FailFromExceptionAsync(ex, ct);
                return;
            }

            // ParameterDescription: one OID per placeholder, using the Parse-declared OID
            // where the driver supplied one, else 0 (unspecified — the driver infers).
            var count = Math.Max(placeholderCount, statement.ParameterTypeOids.Length);
            var oids = new int[count];
            for (var i = 0; i < count; i++)
                oids[i] = i < statement.ParameterTypeOids.Length ? statement.ParameterTypeOids[i] : 0;
            await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.ParameterDescription,
                PgBackend.ParameterDescription(oids), ct);

            await WriteRowDescriptionOrNoDataAsync(columns, ct);
        }

        private async Task DescribePortalAsync(PgPortal portal, CancellationToken ct)
        {
            if (portal.Statement.Sql.IsEmpty)
            {
                await SendEmptyAsync(PgWireProtocol.NoData, ct);
                return;
            }

            ResolvedPortal resolved;
            try
            {
                resolved = await ResolvePortalAsync(portal, ct);
            }
            catch (Exception ex) when (IsQueryPhaseFault(ex))
            {
                await FailFromExceptionAsync(ex, ct);
                return;
            }
            await WriteRowDescriptionOrNoDataAsync(resolved.Columns, ct);
        }

        // ---- Execute (E) -----------------------------------------------------

        private async Task HandleExecuteAsync(byte[] body, CancellationToken ct)
        {
            var reader = new Reader(body);
            var portalName = reader.ReadCString();
            var maxRows = reader.ReadInt32(); // 0 = no limit

            if (!_portals.TryGetValue(portalName, out var portal))
            {
                await FailAsync(PgWireProtocol.SqlStateInvalidSqlStatementName,
                    $"portal \"{portalName}\" does not exist.", ct);
                return;
            }

            if (portal.Statement.Sql.IsEmpty)
            {
                await SendEmptyAsync(PgWireProtocol.EmptyQueryResponse, ct);
                return;
            }

            if (portal.Retained is not null || portal.Completed)
            {
                await ResumePortalAsync(portal, maxRows, ct);
                return;
            }

            ResolvedPortal resolved;
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows;
            var queryToken = _cancellation.BeginQuery(_connectionToken);
            try
            {
                resolved = await ResolvePortalAsync(portal, queryToken);
                rows = await ResolveRowsAsync(portal, resolved, queryToken);
            }
            catch (OperationCanceledException) when (_cancellation.WasCancelRequested && !_connectionToken.IsCancellationRequested)
            {
                // A matching CancelRequest aborted this query. The session survives: emit the
                // standard query_canceled error and enter skip-until-Sync.
                await FailAsync(PgWireProtocol.SqlStateQueryCanceled, PgWireProtocol.QueryCanceledMessage, ct);
                return;
            }
            catch (Exception ex) when (IsQueryPhaseFault(ex))
            {
                await FailFromExceptionAsync(ex, ct);
                return;
            }
            finally
            {
                _cancellation.EndQuery();
            }

            await StreamPortalRowsAsync(portal, resolved, rows, maxRows, ct);
        }

        private async Task StreamPortalRowsAsync(
            PgPortal portal, ResolvedPortal resolved,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int maxRows, CancellationToken ct)
        {
            var take = maxRows <= 0 ? rows.Count : Math.Min(maxRows, rows.Count);
            var columns = resolved.Columns;

            // A row limit that leaves rows behind suspends the portal, which must keep them for the
            // next Execute. They are kept ENCODED (the DataRow bodies the resume writes verbatim)
            // and charged to the session's portal budget BEFORE any row is written, so an
            // over-budget suspension is refused cleanly instead of after a partial result.
            List<byte[]>? retained = null;
            long retainedBytes = 0;
            if (take < rows.Count)
            {
                retained = new List<byte[]>(rows.Count - take);
                for (var i = take; i < rows.Count; i++)
                {
                    var encoded = EncodeDataRow(rows[i], columns);
                    retained.Add(encoded);
                    retainedBytes += encoded.Length;
                }
                if (_portalBytes + retainedBytes > _maxPortalBytes)
                {
                    await FailAsync(PgWireProtocol.SqlStateSessionLimitExceeded,
                        $"suspended portals for this session would retain more than {_maxPortalBytes} bytes of result rows; "
                        + "fetch without a row limit or close portals with Close('P').", ct);
                    return;
                }
            }

            // DataRows are buffered; the PortalSuspended / CommandComplete below flushes them.
            for (var i = 0; i < take; i++)
                await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.DataRow, EncodeDataRow(rows[i], columns), ct, flush: false);

            if (retained is not null)
            {
                portal.Retained = retained;
                portal.RetainedBytes = retainedBytes;
                _portalBytes += retainedBytes;
                await SendEmptyAsync(PgWireProtocol.PortalSuspended, ct);
                return;
            }

            portal.Completed = true;
            await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.CommandComplete,
                PgBackend.CommandComplete($"SELECT {take}"), ct);
        }

        /// <summary>
        /// Continues a suspended portal from its retained rows, releasing each row's bytes from the
        /// session budget as it is written. A completed portal answers an empty result, as in pg.
        /// </summary>
        private async Task ResumePortalAsync(PgPortal portal, int maxRows, CancellationToken ct)
        {
            var retained = portal.Retained;
            if (retained is null)
            {
                await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.CommandComplete,
                    PgBackend.CommandComplete("SELECT 0"), ct);
                return;
            }

            var start = portal.Position;
            var remaining = retained.Count - start;
            var take = maxRows <= 0 ? remaining : Math.Min(maxRows, remaining);
            for (var i = 0; i < take; i++)
            {
                var body = retained[start + i];
                retained[start + i] = Array.Empty<byte>();
                portal.RetainedBytes -= body.Length;
                _portalBytes -= body.Length;
                await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.DataRow, body, ct, flush: false);
            }
            portal.Position = start + take;

            if (portal.Position < retained.Count)
            {
                await SendEmptyAsync(PgWireProtocol.PortalSuspended, ct);
                return;
            }

            ReleaseRetained(portal);
            portal.Completed = true;
            await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.CommandComplete,
                PgBackend.CommandComplete($"SELECT {take}"), ct);
        }

        private static byte[] EncodeDataRow(IReadOnlyDictionary<string, object?> row, IReadOnlyList<PgResultColumn> columns)
        {
            var textValues = new string?[columns.Count];
            for (var c = 0; c < columns.Count; c++)
                textValues[c] = PgValueEncoder.ToText(row.TryGetValue(columns[c].Name, out var v) ? v : null, columns[c].DataType);
            return PgBackend.DataRow(textValues);
        }

        private void ReleaseRetained(PgPortal portal)
        {
            _portalBytes -= portal.RetainedBytes;
            portal.RetainedBytes = 0;
            portal.Retained = null;
        }

        /// <summary>Drops a portal and returns its bound and retained bytes to the session budget.</summary>
        private void ClosePortal(string name)
        {
            if (!_portals.Remove(name, out var portal))
                return;
            ReleaseRetained(portal);
            _portalBytes -= portal.BoundBytes + portal.ResolvedBytes;
        }

        /// <summary>
        /// Ends the implicit autocommit transaction: every portal is destroyed, as pg does at the
        /// end of a transaction. Called at Sync and by the simple-query path (a 'Q' message runs its
        /// own implicit transaction). Portals used to survive Sync, so suspended results piled up
        /// across a session's whole lifetime instead of one Sync batch.
        /// </summary>
        public void EndImplicitTransaction()
        {
            _portals.Clear();
            _portalBytes = 0;
        }

        // ---- Sync (S) / Close (C) -------------------------------------------

        private async Task HandleSyncAsync(CancellationToken ct)
        {
            IsSkipping = false;
            // Sync commits the implicit transaction, which closes every portal (pg protocol: a
            // named portal lasts until the end of the current transaction).
            EndImplicitTransaction();
            await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.ReadyForQuery,
                new[] { PgWireProtocol.TransactionStatusIdle }, ct);
        }

        private async Task HandleCloseAsync(byte[] body, CancellationToken ct)
        {
            var reader = new Reader(body);
            var target = reader.ReadByte();
            var name = reader.ReadCString();

            // Closing a nonexistent statement/portal is NOT an error in pg — it succeeds.
            if (target == PgWireProtocol.DescribeStatement)
            {
                if (_statements.Remove(name, out var closed))
                    _statementBytes -= closed.SqlBytes;
            }
            else if (target == PgWireProtocol.DescribePortal)
            {
                ClosePortal(name);
            }

            await SendEmptyAsync(PgWireProtocol.CloseComplete, ct);
        }

        // ---- portal resolution ----------------------------------------------

        /// <summary>
        /// Whether a statement takes bind parameters: Parse declared parameter types, or its SQL
        /// names a <c>$N</c>. The catalog responder takes no bind values, so such a statement never
        /// routes to it, on Describe and on Execute alike. Describe used to ask the catalog
        /// whatever the statement held while Execute asked only when no value was bound, so the
        /// same statement described as a catalog result and then failed to execute, and a Bind with
        /// no values silently matched nothing against the placeholder.
        /// </summary>
        private static bool HasPlaceholders(PgPreparedStatement statement)
        {
            if (statement.ParameterTypeOids.Length > 0)
                return true;
            try
            {
                return statement.Sql.Statement.ParameterCount > 0;
            }
            catch (PgQueryTranslationException)
            {
                return false; // not the subset grammar; the catalog responder decides on its own text
            }
        }

        /// <summary>Columns + row source of a bound portal, resolved once and cached on it.</summary>
        private sealed class ResolvedPortal
        {
            public required IReadOnlyList<PgResultColumn> Columns { get; init; }
            /// <summary>Non-null for the SQL read path: execute its intent for rows.</summary>
            public PgQueryPlan? Plan { get; init; }
            /// <summary>Non-null for a catalog/introspection portal: rows already materialized.</summary>
            public IReadOnlyList<IReadOnlyDictionary<string, object?>>? CatalogRows { get; init; }
        }

        private async Task<ResolvedPortal> ResolvePortalAsync(PgPortal portal, CancellationToken ct)
        {
            if (portal.Resolved is ResolvedPortal cached) return cached;

            // A prepared catalog/introspection query (no parameters) routes through the SAME
            // catalog responder the simple path uses. Parameterized catalog queries are not
            // matched (the responder takes no bind values); they fall to the translator, which
            // rejects an unknown catalog relation honestly.
            if (_catalog is not null && portal.Parameters.Length == 0 && !HasPlaceholders(portal.Statement))
            {
                var response = await _catalog.TryRespondAsync(_executor, portal.Statement.Sql, _userContext, _endpoint, ct);
                if (response is not null)
                {
                    // The portal keeps these rows until it closes (Sync or Close('P')), so they
                    // are charged to the portal budget like suspended rows; a portal per catalog
                    // query, Executed without a Sync, otherwise pinned a fresh copy each.
                    var rowBytes = PgRetainedSize.Of(response.Rows);
                    if (_portalBytes + rowBytes > _maxPortalBytes)
                        throw new PgQueryTranslationException(
                            $"open portals for this session would retain more than {_maxPortalBytes} bytes of catalog rows; "
                            + "close portals with Close('P') or end the batch with Sync.",
                            PgWireProtocol.SqlStateSessionLimitExceeded);
                    portal.ResolvedBytes = rowBytes;
                    _portalBytes += rowBytes;
                    var catalogResolved = new ResolvedPortal { Columns = response.Columns, CatalogRows = response.Rows };
                    portal.Resolved = catalogResolved;
                    return catalogResolved;
                }
            }

            var plan = await _translator.TranslateAsync(_executor, portal.Statement.Sql, portal.Parameters, _userContext, _endpoint, ct);
            // The portal keeps the translated plan (query tree, filter values, result columns)
            // until it closes, like catalog rows; it was the one thing a resolved portal held
            // that no budget saw, and an IN list keeps a second copy of its values in it.
            var planBytes = PgRetainedSize.Of(plan);
            if (_portalBytes + planBytes > _maxPortalBytes)
                throw new PgQueryTranslationException(
                    $"open portals for this session would retain more than {_maxPortalBytes} bytes of translated plans; "
                    + "close portals with Close('P') or end the batch with Sync.",
                    PgWireProtocol.SqlStateSessionLimitExceeded);
            portal.ResolvedBytes = planBytes;
            _portalBytes += planBytes;
            var resolved = new ResolvedPortal { Columns = plan.Columns, Plan = plan };
            portal.Resolved = resolved;
            return resolved;
        }

        private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ResolveRowsAsync(
            PgPortal portal, ResolvedPortal resolved, CancellationToken ct)
        {
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows;
            if (resolved.CatalogRows is not null)
            {
                rows = resolved.CatalogRows;
            }
            else
            {
                // Bounded once, on the first Execute, before any DataRow: a ceiling-cut
                // result fails here, and a row-limited Execute (max_rows) only ever pages
                // through the already-bounded rows cached below.
                var plan = resolved.Plan!;
                var result = await _executor.ExecuteAsync(plan.Intent, ct);
                rows = plan.BoundRows(result.Rows);
            }
            return rows;
        }

        // ---- helpers ---------------------------------------------------------

        private async Task WriteRowDescriptionOrNoDataAsync(IReadOnlyList<PgResultColumn> columns, CancellationToken ct)
        {
            if (columns.Count == 0)
            {
                await SendEmptyAsync(PgWireProtocol.NoData, ct);
                return;
            }
            await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.RowDescription,
                PgBackend.RowDescription(columns), ct);
        }

        private async Task SendEmptyAsync(byte type, CancellationToken ct)
            => await PgProtocolIO.WriteMessageAsync(_stream, type, Array.Empty<byte>(), ct);

        /// <summary>
        /// Live NAMED entries in a session map. The unnamed ("") statement/portal is excluded
        /// because it always REPLACES on the next Parse/Bind and so cannot accumulate — counting
        /// it would let a client burn its own cap on the one entry every driver always uses.
        /// </summary>
        private static int NamedCount<T>(Dictionary<string, T> map)
            => map.Count - (map.ContainsKey(string.Empty) ? 1 : 0);

        private static short ResolveFormat(IReadOnlyList<short> formatCodes, int index) => formatCodes.Count switch
        {
            0 => PgWireProtocol.FormatText,   // no codes: everything is text
            1 => formatCodes[0],              // one code applies to all values
            _ => formatCodes[index],          // per-value codes
        };

        /// <summary>
        /// Decodes a TEXT-format parameter to a CLR value typed by its pg OID, so a bound
        /// parameter behaves like the equivalent SQL literal when it reaches the filter. An
        /// unspecified OID (0) or an unmapped type stays a string. A value that does not parse
        /// for its declared type raises <see cref="FormatException"/>/<see cref="ArgumentException"/>,
        /// and an out-of-range numeric raises <see cref="OverflowException"/> — the Bind caller
        /// turns any of these into a clean bind error (skip-until-Sync), never an unhandled throw.
        /// The numeric grammars are pinned explicitly (invariant 5): the provider alone only
        /// chooses glyphs — <c>decimal.Parse(s, provider)</c> defaults to
        /// <see cref="NumberStyles.Number"/> and <c>double.Parse</c> to Float|AllowThousands, so a
        /// group-separated token ("1,5") would be ACCEPTED as 15 on every host.
        /// </summary>
        private static object? DecodeTextParameter(int oid, byte[] raw)
        {
            var text = Encoding.UTF8.GetString(raw);
            return oid switch
            {
                PgTypeMap.OidBool => ParseBool(text),
                PgTypeMap.OidInt2 or PgTypeMap.OidInt4 or PgTypeMap.OidInt8
                    => long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture),
                PgTypeMap.OidFloat4 or PgTypeMap.OidFloat8
                    => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                PgTypeMap.OidNumeric => decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                PgTypeMap.OidUuid => Guid.Parse(text),
                // The clock reading as written: PostgreSQL ignores a zone on a date or timestamp value.
                // DateTime.Parse would move a value that carries one into the host's zone.
                PgTypeMap.OidDate or PgTypeMap.OidTimestamp
                    => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).DateTime,
                _ => text, // text/varchar/unspecified: keep the string
            };
        }

        private static bool ParseBool(string text) => text switch
        {
            "t" or "true" or "TRUE" or "1" or "yes" or "on" => true,
            "f" or "false" or "FALSE" or "0" or "no" or "off" => false,
            _ => throw new FormatException($"invalid boolean parameter '{text}'."),
        };

        private static bool IsQueryPhaseFault(Exception ex)
            => ex is not (IOException or OperationCanceledException or EndOfStreamException or PgProtocolException);

        private async Task FailFromExceptionAsync(Exception ex, CancellationToken ct)
        {
            var (sqlState, message) = PgQueryError.Map(ex);
            _logger.LogWarning(ex, "pgwire extended query failed ({SqlState}): {Message}", sqlState, BifrostQL.Server.Logging.LogText.Escape(ex.Message));
            await FailAsync(sqlState, message, ct);
        }

        /// <summary>Emits an ErrorResponse and enters skip-until-Sync, per the extended protocol.</summary>
        private async Task FailAsync(string sqlState, string message, CancellationToken ct)
        {
            IsSkipping = true;
            await PgProtocolIO.WriteMessageAsync(_stream, PgWireProtocol.ErrorResponse,
                PgBackend.ErrorResponse(sqlState, message, PgWireProtocol.SeverityError), ct);
        }

        /// <summary>
        /// Minimal big-endian reader over a message body with bounds checks. A plain (non-ref)
        /// struct over the body array so it can be used inside the async message handlers.
        /// </summary>
        private struct Reader
        {
            private readonly byte[] _body;
            private int _offset;
            public Reader(byte[] body) { _body = body; _offset = 0; }

            public byte ReadByte()
            {
                Require(1);
                return _body[_offset++];
            }

            public short ReadInt16()
            {
                Require(2);
                var v = BinaryPrimitives.ReadInt16BigEndian(_body.AsSpan(_offset, 2));
                _offset += 2;
                return v;
            }

            public int ReadInt32()
            {
                Require(4);
                var v = BinaryPrimitives.ReadInt32BigEndian(_body.AsSpan(_offset, 4));
                _offset += 4;
                return v;
            }

            public byte[] ReadBytes(int length)
            {
                if (length < 0) throw new PgProtocolException($"negative field length {length}.");
                Require(length);
                var slice = _body.AsSpan(_offset, length).ToArray();
                _offset += length;
                return slice;
            }

            public string ReadCString()
            {
                var end = _offset;
                while (end < _body.Length && _body[end] != 0) end++;
                if (end >= _body.Length) throw new PgProtocolException("unterminated C-string in message body.");
                var text = Encoding.UTF8.GetString(_body, _offset, end - _offset);
                _offset = end + 1;
                return text;
            }

            // "count > remaining", never "_offset + count > length": a Bind value length near
            // int.MaxValue wraps that sum negative, slips past the check, and AsSpan then throws
            // ArgumentOutOfRangeException outside the handler's catch filter (invariant 1).
            private readonly void Require(int count)
            {
                if (count > _body.Length - _offset)
                    throw new PgProtocolException("extended-protocol message body is truncated.");
            }
        }
    }

    /// <summary>
    /// A named or unnamed prepared statement: the raw SQL and the Parse-declared parameter
    /// type OIDs (may be shorter than the actual <c>$N</c> count, in which case the extra
    /// placeholders are inferred). Immutable — re-Parse replaces the map entry.
    /// </summary>
    /// <param name="SqlBytes">Bytes charged to the session statement budget (0 for the unnamed statement).</param>
    /// <param name="RetainedBytes">What the statement holds (text, cached parse, OIDs; <see cref="PgRetainedSize"/>), charged to every portal bound from it.</param>
    internal sealed record PgPreparedStatement(PgSql Sql, int[] ParameterTypeOids, long SqlBytes = 0, long RetainedBytes = 0);

    /// <summary>
    /// A bound portal: the prepared statement plus this bind's parameter values, and the
    /// lazily-resolved plan + executed rows (with a resume position for row-limited Execute).
    /// A re-Bind to the same portal name creates a fresh instance, discarding cached rows.
    /// </summary>
    internal sealed class PgPortal
    {
        public PgPortal(PgPreparedStatement statement, object?[] parameters)
        {
            Statement = statement;
            Parameters = parameters;
        }

        public PgPreparedStatement Statement { get; }
        public object?[] Parameters { get; }

        /// <summary>Columns + row source, resolved once on first Describe/Execute.</summary>
        internal object? Resolved { get; set; }

        /// <summary>
        /// Encoded DataRow bodies a suspended portal still owes, kept for row-limited resume and
        /// charged to the session's portal byte budget. Null when the portal is not suspended.
        /// </summary>
        public List<byte[]>? Retained { get; set; }

        /// <summary>Bytes of <see cref="Retained"/> not yet written, as charged to the session budget.</summary>
        public long RetainedBytes { get; set; }

        /// <summary>
        /// Received parameter bytes plus what the pinned statement holds, charged to the session
        /// portal budget at Bind and refunded when the portal closes.
        /// </summary>
        public long BoundBytes { get; init; }

        /// <summary>Catalog rows the resolved portal caches, charged to the portal budget until it closes.</summary>
        public long ResolvedBytes { get; set; }

        /// <summary>Next index into <see cref="Retained"/>; advanced by each row-limited Execute.</summary>
        public int Position { get; set; }

        /// <summary>True once every row was sent; a further Execute returns an empty result.</summary>
        public bool Completed { get; set; }
    }
}
