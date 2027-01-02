using System.Globalization;
using BifrostQL.Core.Utils;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules;

/// <summary>
/// Optimistic-concurrency (lost-update prevention) on the write path. For a table
/// carrying <c>concurrency-token: &lt;column&gt;</c>, an UPDATE must carry the token
/// value the client last read, which is null for a row that holds no version yet. This transformer:
/// <list type="bullet">
/// <item>ANDs <c>token = @clientVersion</c> into the UPDATE WHERE (via AdditionalFilter),
/// so a row whose token has moved matches nothing; in a statement that a batch's rows share, a
/// whole-number token is compared with the row's staged one instead (<see cref="StagedVersionGuard"/>);</item>
/// <item>bumps the token in the SET (increment for a numeric token, a fresh timestamp
/// for a datetime token) so every write advances it;</item>
/// <item>sets <see cref="MutationTransformResult.ConflictOnNoRows"/> so the executor
/// turns a zero-row update into a CONFLICT instead of a silent no-op.</item>
/// </list>
/// Configuration: <c>"dbo.orders { concurrency-token: row_version }"</c>.
///
/// Priority 60 — below soft-delete (100) so it runs before the DELETE→UPDATE rewrite,
/// and its predicate AND-combines with tenant/soft-delete/policy filters. Applies only
/// to UPDATE (an INSERT starts a new row; a DELETE is not token-guarded here).
///
/// Token type support: numeric (incremented), datetime (restamped), and a SQL Server
/// <c>rowversion</c> (guarded only: the engine advances it, and it leaves the SET). Other
/// DB-managed tokens (Postgres <c>xmin</c>) are rejected with a clear error rather than
/// silently left un-bumped.
/// </summary>
public sealed class ConcurrencyMutationTransformer : MetadataMutationTransformerBase
{
    public const string MetadataKey = MetadataKeys.Concurrency.Token;

    private static readonly HashSet<string> NumericTypes = new(StringComparer.Ordinal)
    {
        "Int", "Short", "Byte", "BigInt", "Decimal",
    };

    public ConcurrencyMutationTransformer() : base(MetadataKey, priority: 60) { }

    public override string ModuleName => MetadataKeys.Concurrency.Token;

    /// <summary>Guards writes only — an INSERT has no prior version, a DELETE is not token-scoped here.</summary>
    public override bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
        => mutationType == MutationType.Update && !context.ReadsRowScopeOnly && base.AppliesTo(table, mutationType, context);

    protected override MutationTransformResult TransformCore(
        IDbTable table,
        MutationType mutationType,
        Dictionary<string, object?> data,
        MutationTransformContext context,
        string columnName)
    {
        var column = table.ColumnLookup[columnName];

        // The token of a change that was queued without the version its requester read may be the very
        // number somebody else's edit gave the row since.
        if (!ApprovalInterceptMutationHook.HoldsTokenAsRead(context))
            return new()
            {
                MutationType = mutationType, Data = data,
                Errors = new[] { ApprovalInterceptMutationHook.ReplayWithoutTokenMessage },
                ErrorCode = BifrostExecutionError.ConflictCode,
            };

        // The chain rekeys its input to database column names before the first
        // transformer runs, so the token is addressed by its column name here.
        var tokenKey = data.Keys.FirstOrDefault(k =>
            string.Equals(k, columnName, StringComparison.OrdinalIgnoreCase));

        // A row can hold no version: its token is null (it was there before the column was), or a MySQL
        // zero date, which reads as null. The null the caller read is then the version to compare.
        var canHoldNone = column.ReadsNull && !context.Model.TypeMapper.IsRowVersion(column.EffectiveDataType);
        if (tokenKey == null || (data[tokenKey] == null && !canHoldNone))
            return Rejected(
                $"The update must include the concurrency token column '{column.GraphQlName}' (the version the row was read at).",
                $"Missing concurrency token '{columnName}' on table '{table.TableSchema}.{table.DbName}'.",
                mutationType, data, BifrostExecutionError.InvalidValueCode);

        var clientVersion = data[tokenKey];
        ApprovalInterceptMutationHook.KeepRequestedValue(table, context, columnName, clientVersion);
        if (context.Model.TypeMapper.IsRowVersion(column.EffectiveDataType))
            return GuardRowVersion(table, mutationType, data, columnName, column, tokenKey, clientVersion!);

        var graphQlType = context.Model.TypeMapper.GetGraphQlType(column.EffectiveDataType);
        if (!TryBump(column.EffectiveDataType, graphQlType, clientVersion, out var bumped, out var reason, out var code))
            return Rejected(
                $"The concurrency token '{column.GraphQlName}' {reason}.",
                $"Unbumpable concurrency token '{columnName}' on table '{table.TableSchema}.{table.DbName}': {reason}.",
                mutationType, data, code);

        // SET the bumped token; WHERE guards on the client's value: bound as a param, or read from the
        // staged row when a batch's rows share the statement (StagedVersionGuard).
        var next = new Dictionary<string, object?>(data) { [tokenKey] = bumped };
        return new MutationTransformResult
        {
            MutationType = MutationType.Update,
            Data = next,
            AdditionalFilter = clientVersion is null
                ? TableFilterFactory.IsNull(table, columnName)
                : context.StagedVersion?.TryTake(column, clientVersion) == true
                ? null
                : graphQlType == "DateTime"
                    ? DateTimeGuard(table, columnName, clientVersion)
                    : TableFilterFactory.Equals(table, columnName, clientVersion),
            ConflictOnNoRows = true,
        };
    }

    /// <summary>
    /// The check for a date-time that keeps no zone. A token that names none is compared as a time, not
    /// as text, because SQLite stores text and answers a read with a <c>T</c> where the row may
    /// hold a space. A token with a zone comes from a SQLite row holding one, which every new token held
    /// once: a read answers it in the host's zone, so it is matched as the UTC text of the same instant.
    /// </summary>
    private static TableFilter DateTimeGuard(IDbTable table, string columnName, object clientVersion)
    {
        if (clientVersion is string text && DateTime.TryParseExact(
                text, ZonelessFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return TableFilterFactory.Equals(table, columnName, time);
        DateTimeOffset? instant = clientVersion switch
        {
            DateTimeOffset offset => offset,
            string zoned when DateTimeOffset.TryParseExact(
                zoned, ZonedFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) => parsed,
            _ => null,
        };
        if (instant is not { } at)
            return TableFilterFactory.Equals(table, columnName, clientVersion);
        var spellings = ZonedFormats.Select(f => (object?)at.ToUniversalTime().ToString(f, CultureInfo.InvariantCulture));
        return TableFilterFactory.In(table, columnName,
            (clientVersion is string sent ? spellings.Append(sent) : spellings).ToList());
    }

    private static readonly string[] ZonelessFormats = { "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss.FFFFFFF" };
    private static readonly string[] ZonedFormats = { "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd HH:mm:ss.FFFFFFFzzz" };

    /// <summary>
    /// A database-managed row version (SQL Server <c>rowversion</c>): the engine advances
    /// it on every write, so Bifrost only guards. The client's value (base64 on the wire,
    /// the shape a read returns) is decoded and bound as binary in the WHERE, and the token
    /// leaves the SET: the column is read-only, and writing it would fail in the database.
    /// </summary>
    private static MutationTransformResult GuardRowVersion(
        IDbTable table, MutationType mutationType, Dictionary<string, object?> data,
        string columnName, ColumnDto column, string tokenKey, object clientVersion)
    {
        if (!TryDecodeRowVersion(clientVersion, out var version))
            return Rejected(
                $"The concurrency token '{column.GraphQlName}' carried a value that is not a base64 row version.",
                $"Undecodable row-version token '{columnName}' on table '{table.TableSchema}.{table.DbName}'.",
                mutationType, data, BifrostExecutionError.InvalidValueCode);

        var next = new Dictionary<string, object?>(data);
        next.Remove(tokenKey);
        return new MutationTransformResult
        {
            MutationType = MutationType.Update,
            Data = next,
            AdditionalFilter = TableFilterFactory.Equals(table, columnName, version),
            ConflictOnNoRows = true,
        };
    }

    private static bool TryDecodeRowVersion(object clientVersion, out byte[] version)
    {
        switch (clientVersion)
        {
            case byte[] bytes:
                version = bytes;
                return true;
            case string text:
                try
                {
                    version = Convert.FromBase64String(text);
                    return version.Length > 0;
                }
                catch (FormatException)
                {
                    break;
                }
        }
        version = Array.Empty<byte>();
        return false;
    }

    /// <summary>
    /// Computes the next token: a numeric token increments (from no version to 1), a datetime token
    /// restamps to now. Any other type is unsupported (DB-managed tokens are rejected upstream): the
    /// model's fault, so <paramref name="code"/> is null for it, and the caller's otherwise.
    /// </summary>
    private static bool TryBump(string dataType, string graphQlType, object? clientVersion, out object? bumped, out string reason, out string? code)
    {
        code = null;
        if (NumericTypes.Contains(graphQlType))
        {
            try
            {
                // A Decimal token keeps decimal range and precision; integer tokens use
                // checked long arithmetic so an at-max token surfaces as a clean error,
                // not a silent wrap to a negative value or an unhandled OverflowException.
                bumped = graphQlType == "Decimal"
                    ? checked(DecimalConvert.ToDecimal(clientVersion ?? 0m) + 1m)
                    : (object)checked(Convert.ToInt64(clientVersion, CultureInfo.InvariantCulture) + 1);
            }
            catch (OverflowException)
            {
                bumped = null;
                code = BifrostExecutionError.InvalidValueCode;
                reason = "carried a version value outside the representable range and cannot be advanced";
                return false;
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException)
            {
                // A wire that carries the token as text (a gRPC decimal, any RESP value) sent other text.
                bumped = null;
                code = BifrostExecutionError.InvalidValueCode;
                reason = "carried a value that is not a number";
                return false;
            }
            reason = "";
            return true;
        }
        // By the column's type too: PostgreSQL's timestamps are String in GraphQL. A date does not advance.
        if (graphQlType is "DateTime" or "DateTimeOffset"
            || (TemporalColumnTypes.IsTimestamp(dataType) && StringNormalizer.NormalizeType(dataType) != "date"))
        {
            bumped = TemporalColumnTypes.UtcNow(dataType);
            reason = "";
            return true;
        }
        bumped = null;
        reason = $"has unsupported type '{graphQlType}' — only numeric and datetime tokens are supported (DB-managed xmin tokens are not supported)";
        return false;
    }

    /// <summary>
    /// Aborts the update with the identifier-free <paramref name="wireMessage"/> while
    /// recording the model-derived <paramref name="detail"/> (<c>schema.table</c>)
    /// server-side through the shared <see cref="BifrostErrorSink"/> seam — the same
    /// treatment the lost-update <c>CONFLICT</c> receives. <paramref name="code"/> is
    /// <c>INVALID_VALUE</c> for a token the caller left out or sent unusable, and null for a
    /// token column no caller can use. The sink's sanitized exception is unused and kept only
    /// for its log/sanitize pair.
    /// </summary>
    private static MutationTransformResult Rejected(
        string wireMessage, string detail, MutationType mutationType, Dictionary<string, object?> data, string? code)
    {
        _ = BifrostErrorSink.Sanitized(wireMessage, detail, nameof(TransformCore), code);
        return new() { MutationType = mutationType, Data = data, Errors = new[] { wireMessage }, ErrorCode = code };
    }
}
