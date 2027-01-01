using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// One page of a SCAN enumeration: the matched keys (already formatted as
    /// <c>&lt;table&gt;:&lt;pk…&gt;</c>) and the primary-key position to resume after. A null
    /// <see cref="NextAfterKey"/> means the enumeration is complete — the handler emits the terminal
    /// cursor <c>0</c>.
    /// </summary>
    internal readonly record struct RespScanPage(
        IReadOnlyList<string> Keys, IReadOnlyList<string>? NextAfterKey);

    /// <summary>
    /// The keyset-pagination engine behind <c>SCAN</c>. A SCAN over <c>&lt;table&gt;:*</c> maps to the
    /// EXISTING <see cref="GqlObjectQuery"/> pagination surface — Sort (ORDER BY the primary key,
    /// ascending, in schema order), Filter (<c>WHERE pk &gt; last-cursor-position</c>) and Limit — executed
    /// through <see cref="IQueryIntentExecutor"/> under the caller's identity. Keyset (not OFFSET)
    /// pagination is used deliberately: it is stable under concurrent inserts and matches the Redis SCAN
    /// contract of eventual full iteration, and a cursor names ONLY a primary-key position
    /// (<see cref="RespScanCursors"/>).
    ///
    /// <para><b>The cursor cannot widen visibility.</b> The position it names becomes a <c>pk &gt; …</c>
    /// predicate and nothing else; the tenant/policy/soft-delete transformer pipeline ANDs its own scope
    /// onto that predicate inside the executor (see <see cref="GqlObjectQuery.AddSqlParameterized"/> — the
    /// node's Filter is augmented with tenant/soft-delete scope before SQL is built), so a position can
    /// at most skip ahead WITHIN the caller's own visible set — never step into rows outside it.
    /// The engine also projects ONLY the primary-key columns, so no other row data is materialized during
    /// enumeration.</para>
    /// </summary>
    internal static class RespScanEngine
    {
        /// <summary>
        /// Fetches one keyset page of primary keys for <paramref name="table"/> starting strictly after
        /// <paramref name="afterKey"/> (null → from the beginning). The page comes from
        /// <paramref name="window"/>, the <see cref="RowProbeWindow"/> for the client's COUNT: the query
        /// carries <see cref="RowProbeWindow.Fetch"/> rows, and when the extra row is present there are
        /// more pages and the last emitted row's PK becomes the next cursor position; otherwise the page
        /// is final. Sizing the probe from the window, not from COUNT + 1, is what keeps a
        /// <c>max-query-rows</c> ceiling below COUNT from reading as the last page: SQL generation
        /// clamps the LIMIT, so a COUNT + 1 probe never saw its sentinel and ended the enumeration early.
        /// </summary>
        public static async Task<RespScanPage> ScanAsync(
            IQueryIntentExecutor executor,
            IDbTable table,
            string keyPrefix,
            IReadOnlyList<object?>? afterKey,
            RowProbeWindow window,
            IDictionary<string, object?> userContext,
            string? endpoint,
            CancellationToken cancellationToken)
        {
            var keyColumns = table.KeyColumns.ToList();
            var query = BuildScanQuery(table, keyColumns);
            if (afterKey is not null)
                query.Filter = BuildKeysetFilter(keyColumns, afterKey, table);
            // Peek one past the page so the terminal page can report cursor 0 without a trailing empty round-trip.
            query.Limit = window.Fetch;

            var intent = new QueryIntent
            {
                Query = query,
                UserContext = UserContexts.Copy(userContext),
                Endpoint = endpoint,
            };
            var result = await executor.ExecuteAsync(intent, cancellationToken);

            var hasMore = window.HasMore(result.Rows.Count);
            var emitted = hasMore ? result.Rows.Take(window.Page).ToList() : result.Rows;

            var keys = new List<string>(emitted.Count);
            foreach (var row in emitted)
                keys.Add(FormatKey(keyPrefix, keyColumns, row));

            // The cursor carries the same segment text the last key did, so it resumes exactly after
            // that key (a datetime keeps its fraction of a second).
            var nextAfterKey = hasMore
                ? keyColumns.Select(c => RespReadEngine.FormatKeySegment(c, emitted[^1].GetValueOrDefault(c.DbName))).ToList()
                : null;

            return new RespScanPage(keys, nextAfterKey);
        }

        /// <summary>Projects ONLY the primary-key columns, ordered ascending by the whole PK in schema order.</summary>
        private static GqlObjectQuery BuildScanQuery(IDbTable table, IReadOnlyList<ColumnDto> keyColumns)
        {
            var query = new GqlObjectQuery
            {
                DbTable = table,
                SchemaName = table.TableSchema,
                TableName = table.DbName,
                GraphQlName = table.GraphQlName,
                Path = table.GraphQlName,
            };
            foreach (var column in keyColumns)
            {
                query.ScalarColumns.Add(new GqlObjectColumn(column.DbName));
                query.Sort.Add($"{column.GraphQlName}_asc");
            }
            return query;
        }

        /// <summary>
        /// Builds the lexicographic "primary key strictly greater than <paramref name="afterValues"/>"
        /// predicate: for key columns c0…cN it is
        /// <c>(c0 &gt; v0) OR (c0 = v0 AND c1 &gt; v1) OR … OR (c0 = v0 AND … AND cN &gt; vN)</c>. For a
        /// single-column PK this collapses to <c>c0 &gt; v0</c>. Only the PK position is expressed — never
        /// any tenant/policy data (the pipeline ANDs that in independently).
        /// </summary>
        private static TableFilter BuildKeysetFilter(
            IReadOnlyList<ColumnDto> keyColumns, IReadOnlyList<object?> afterValues, IDbTable table)
        {
            static Dictionary<string, object?> Predicate(ColumnDto column, string op, object? value) =>
                new() { [column.GraphQlName] = new Dictionary<string, object?> { [op] = value } };

            if (keyColumns.Count == 1)
                return TableFilter.FromObject(
                    Predicate(keyColumns[0], FilterOperators.Gt, afterValues[0]), table);

            var orTerms = new List<object?>(keyColumns.Count);
            for (var i = 0; i < keyColumns.Count; i++)
            {
                if (i == 0)
                {
                    orTerms.Add(Predicate(keyColumns[0], FilterOperators.Gt, afterValues[0]));
                    continue;
                }

                var andParts = new List<object?>(i + 1);
                for (var j = 0; j < i; j++)
                    andParts.Add(Predicate(keyColumns[j], FilterOperators.Eq, afterValues[j]));
                andParts.Add(Predicate(keyColumns[i], FilterOperators.Gt, afterValues[i]));
                orTerms.Add(new Dictionary<string, object?> { ["and"] = andParts });
            }

            return TableFilter.FromObject(new Dictionary<string, object?> { ["or"] = orTerms }, table);
        }

        /// <summary>Formats a resolved row's PK as the Redis key <c>&lt;prefix&gt;:&lt;pk1&gt;[:&lt;pk2&gt;…]</c>,
        /// each part through <see cref="RespReadEngine.FormatKeySegment"/>, so the emitted key round-trips
        /// into GET/HGETALL for the same namespace.</summary>
        private static string FormatKey(
            string keyPrefix, IReadOnlyList<ColumnDto> keyColumns, IReadOnlyDictionary<string, object?> row)
        {
            var sb = new StringBuilder(keyPrefix);
            foreach (var column in keyColumns)
            {
                sb.Append(RespProtocol.KeySeparator);
                sb.Append(RespReadEngine.FormatKeySegment(column, row.GetValueOrDefault(column.DbName)));
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// What a SCAN cursor was issued for, and what a continuation must match: each field is derived
    /// from the LIVE request. A cursor issued for one table, one MATCH pattern, or one caller resumes
    /// nothing else.
    ///
    /// <para>The page size is deliberately NOT bound: Redis treats COUNT as a hint a client may vary
    /// between calls of the same iteration, so binding it would reject legitimate clients.</para>
    /// </summary>
    internal readonly record struct RespScanBinding(
        string TableKey, string MatchPattern, string IdentityFingerprint);

    /// <summary>
    /// One connection's SCAN cursors. A Redis client parses the cursor as an unsigned 64-bit integer,
    /// too small to carry a primary-key position, so the server keeps the position and hands out a
    /// number that names it.
    ///
    /// <para>The number is random and stays below <see cref="long.MaxValue"/> (StackExchange.Redis
    /// reads it signed). It means something only on the connection that was given it: no other
    /// connection can use it, and there is nothing in it to read or alter. A continuation is matched
    /// against the live <see cref="RespScanBinding"/>. The table holds at most
    /// <see cref="MaxCursors"/> positions, dropping the oldest, and an entry expires after the
    /// cursor lifetime. Containment of rows never rests on any of this: every page is fetched through
    /// <c>IQueryIntentExecutor</c>, which ANDs tenant, soft-delete and policy predicates on.</para>
    ///
    /// <para><b>An unknown, expired or mismatched cursor is ONE outcome</b>, refused explicitly —
    /// never treated as "start from the top".</para>
    ///
    /// <para>Not thread-safe: a connection runs one command at a time.</para>
    /// </summary>
    internal sealed class RespScanCursors
    {
        /// <summary>
        /// Positions one connection holds. An iteration only ever needs its latest one, so this is
        /// how many iterations a multiplexed connection can have in flight at once.
        /// </summary>
        public const int MaxCursors = 64;

        private readonly Dictionary<long, Entry> _entries = new();
        private readonly Queue<long> _issueOrder = new();

        private sealed record Entry(RespScanBinding Binding, IReadOnlyList<string> Segments, DateTimeOffset IssuedAt);

        public int Count => _entries.Count;

        /// <summary>Keeps the position after <paramref name="segments"/> and returns the cursor naming it.</summary>
        public string Issue(IReadOnlyList<string> segments, RespScanBinding binding, DateTimeOffset now)
        {
            ArgumentNullException.ThrowIfNull(segments);
            while (_entries.Count >= MaxCursors)
                _entries.Remove(_issueOrder.Dequeue());

            long id;
            do
            {
                id = (long)(BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(sizeof(ulong))) >> 1);
            }
            while (id == 0 || _entries.ContainsKey(id));

            _entries[id] = new Entry(binding, segments, now);
            _issueOrder.Enqueue(id);
            return id.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Looks <paramref name="cursor"/> up against a binding derived from the live request. The
        /// Redis start sentinel <c>0</c> resumes with <paramref name="segments"/> = null (begin from
        /// the first row). A cursor stays usable until it expires or is dropped, so a client may send
        /// a page again.
        /// </summary>
        public bool TryResume(
            string cursor, RespScanBinding binding, DateTimeOffset now, TimeSpan ttl,
            out IReadOnlyList<string>? segments)
        {
            segments = null;
            if (cursor == RespProtocol.ScanStartCursor)
                return true;
            if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !_entries.TryGetValue(id, out var entry)
                || entry.Binding != binding)
                return false;
            var age = now - entry.IssuedAt;
            if (age < TimeSpan.Zero || age > ttl)
                return false;

            segments = entry.Segments;
            return true;
        }

        /// <summary>Drops every position (RESET).</summary>
        public void Clear()
        {
            _entries.Clear();
            _issueOrder.Clear();
        }
    }
}
