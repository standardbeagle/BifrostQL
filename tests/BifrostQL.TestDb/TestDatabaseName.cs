using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BifrostQL.TestDb;

/// <summary>
/// The name of a scratch test database. It encodes everything the stale-database sweep needs to
/// decide, without a side table: <c>bft_{yyyyMMddHHmmss}_{host}_{pid}_{seq}_{purpose}</c>.
/// <list type="bullet">
/// <item><c>bft_</c>: the fixed prefix. The sweep never touches a name without it (or an exact
/// legacy pattern, <see cref="TryParseLegacy"/>).</item>
/// <item>The UTC creation time, second resolution, so names sort by age.</item>
/// <item><c>host</c>: six hex digits of a hash of the machine name. The containers are
/// loopback-only, but a CI runner or a second box pointed at them would otherwise make a live
/// pid on this machine look like the owner.</item>
/// <item><c>pid</c>: the owning test process.</item>
/// <item><c>seq</c>: four hex digits of a per-process counter, so two databases a process
/// creates in the same second for the same purpose never collide.</item>
/// <item><c>purpose</c>: up to <see cref="MaxPurposeLength"/> characters of <c>[a-z0-9_]</c>.</item>
/// </list>
/// The longest name is 62 characters, inside Postgres's 63, MySQL's 64 and SQL Server's 128. It
/// is lowercase and needs no escaping inside <c>"..."</c>, <c>`...`</c> or <c>[...]</c>.
/// </summary>
public sealed record TestDatabaseName(DateTime CreatedUtc, string Host, int ProcessId, int Sequence, string Purpose)
{
    public const string Prefix = "bft_";
    public const int MaxPurposeLength = 20;

    /// <summary>The longest name <see cref="ToString"/> produces.</summary>
    public const int MaxLength = 4 + 14 + 1 + 6 + 1 + 10 + 1 + 4 + 1 + MaxPurposeLength;

    private const string TimeFormat = "yyyyMMddHHmmss";

    private static readonly Regex Shape = new(
        @"^bft_(?<time>\d{14})_(?<host>[0-9a-f]{6})_(?<pid>\d{1,10})_(?<seq>[0-9a-f]{4})_(?<purpose>[a-z0-9_]{1,20})$",
        RegexOptions.CultureInvariant);

    private static int _sequence = -1;

    /// <summary>This machine's host tag.</summary>
    public static string ThisHost { get; } = HostTag(Environment.MachineName);

    /// <summary>A fresh name for a database this process creates now.</summary>
    public static TestDatabaseName New(string purpose, DateTime? nowUtc = null)
        => new(
            Truncate(nowUtc ?? DateTime.UtcNow),
            ThisHost,
            Environment.ProcessId,
            Interlocked.Increment(ref _sequence) & 0xFFFF,
            SanitizePurpose(purpose));

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture,
            $"{Prefix}{CreatedUtc.ToString(TimeFormat, CultureInfo.InvariantCulture)}_{Host}_{ProcessId}_{Sequence:x4}_{Purpose}");

    /// <summary>Parses a name <see cref="ToString"/> produced; anything else is not ours.</summary>
    public static bool TryParse(string name, out TestDatabaseName parsed)
    {
        parsed = null!;
        var match = Shape.Match(name);
        if (!match.Success)
            return false;
        if (!DateTime.TryParseExact(match.Groups["time"].Value, TimeFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created))
            return false;
        if (!int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            return false;
        var sequence = int.Parse(match.Groups["seq"].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        parsed = new TestDatabaseName(DateTime.SpecifyKind(created, DateTimeKind.Utc), match.Groups["host"].Value, pid, sequence, match.Groups["purpose"].Value);
        return true;
    }

    /// <summary>
    /// The purpose a caller passes, reduced to <c>[a-z0-9_]</c>: lowercased, every other
    /// character becomes <c>_</c>, runs collapse, and it is cut to <see cref="MaxPurposeLength"/>.
    /// </summary>
    public static string SanitizePurpose(string purpose)
    {
        var builder = new StringBuilder(purpose.Length);
        foreach (var ch in purpose.ToLowerInvariant())
        {
            var keep = ch is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (keep)
                builder.Append(ch);
            else if (builder.Length > 0 && builder[^1] != '_')
                builder.Append('_');
        }
        var text = builder.ToString().Trim('_');
        if (text.Length > MaxPurposeLength)
            text = text[..MaxPurposeLength].TrimEnd('_');
        return text.Length == 0 ? "db" : text;
    }

    internal static string HostTag(string machineName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(machineName.ToUpperInvariant()));
        return Convert.ToHexString(hash, 0, 3).ToLowerInvariant();
    }

    private static DateTime Truncate(DateTime utc)
        => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    // Names the ad-hoc tests created before this helper: a literal prefix, '_', then Guid "N"
    // (32 lowercase hex digits). Every prefix below was read off a `$"{prefix}_{Guid.NewGuid():N}"`
    // in tests/BifrostQL.Integration.Test before the migration (git show 998e2aa2), including the
    // prefixes callers passed to PostgresGraphQlHost.StartAsync and PerfDatabase.CreateAsync.
    private static readonly HashSet<string> LegacyPrefixes = new(StringComparer.Ordinal)
    {
        "bifrost_test", "bifrost_bulktx", "bifrost_enum_test", "bifrost_undo", "bifrost_fts_idx",
        "bifrost_enum_int", "bifrost_full_int", "bifrost_type_roundtrip", "bifrost_db_error_passthrough",
        "bifrost_hist_outbox", "bifrost_opid_race", "bifrost_hist_key", "bifrost_uuid_key",
        "bifrost_react_bulk", "bifrost_ret_key", "bifrost_ret", "bifrost_schema_test", "bifrost_op",
        "bifrost_bulk", "bifrost_dt", "bifrost_sync_lock", "bifrost_ucf", "bifrost_ws", "bq_dflt",
        "bq_pivot_ai", "bifrost_lp", "BifrostEnumInt", "BifrostFullInt", "BifrostSchemaTest", "BifrostZeroWindow",
        // PostgresGraphQlHost.StartAsync callers.
        "bifrost_request_filter", "bifrost_mutation_state", "bifrost_operation_delta",
        "bifrost_operation_id_concurrency", "bifrost_query_all", "bifrost_write_origin", "bifrost_admin_role",
        "bifrost_batch_action_index", "bifrost_constraint_mapping", "bifrost_constraint_codes",
        "bifrost_denial_first", "bifrost_hook_applies", "bifrost_host_populated", "bifrost_mutation_forms",
        "bifrost_operation_id_operation", "bifrost_operation_id_record", "bifrost_pivot_long_label",
        "bifrost_pivot_row_ceiling", "bifrost_statement_timeout", "bifrost_statement_cancel",
        "bifrost_tenant_composite_fk", "bifrost_sync_race", "bifrost_uuid_join", "bifrost_set_aware_hook",
        "bifrost_tree_set_based", "bifrost_constraint_messages",
        // PerfDatabase.CreateAsync callers.
        "bifrost_perf_eav", "bifrost_perf_nested", "bifrost_perf_rawcap",
    };

    /// <summary>
    /// True when <paramref name="name"/> is a database the pre-helper tests created: a known
    /// legacy prefix followed by a whole Guid. Postgres silently cut names longer than 63
    /// characters, so a 63-character Postgres name may carry a shortened Guid.
    /// </summary>
    public static bool TryParseLegacy(string name, TestEngine engine)
    {
        // A prefix may itself contain '_', so try each split point from the right.
        for (var cut = name.LastIndexOf('_'); cut > 0; cut = name.LastIndexOf('_', cut - 1))
        {
            var prefix = name[..cut];
            var guid = name[(cut + 1)..];
            if (!LegacyPrefixes.Contains(prefix) || !IsLowerHex(guid))
                continue;
            if (guid.Length == 32)
                return true;
            if (engine == TestEngine.Postgres && name.Length == 63 && guid.Length is >= 16 and < 32)
                return true;
        }
        return false;
    }

    private static bool IsLowerHex(string text)
        => text.Length > 0 && text.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}
