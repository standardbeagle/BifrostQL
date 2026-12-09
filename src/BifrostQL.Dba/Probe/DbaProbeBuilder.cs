using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Probe;

/// <summary>Assembles a <see cref="DbaCapabilities"/>: every feature starts Ok and the probe marks what it found missing.</summary>
internal sealed class DbaProbeBuilder
{
    private readonly BifrostDbProvider _engine;
    private readonly Dictionary<string, DbaSection<object>> _features = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _flags = new(StringComparer.Ordinal);
    private DbaSection<object> _serverCapture = DbaFlag.Ok();

    public DbaProbeBuilder(BifrostDbProvider engine)
    {
        _engine = engine;
        foreach (var feature in DbaFeatures.All)
            _features[feature] = DbaFlag.Ok();
    }

    public string Version { get; set; } = "";
    public int MajorVersion { get; set; }
    public string? Edition { get; set; }
    public DbaWriteAbility CanWriteDdl { get; set; } = DbaWriteAbility.Unknown;
    public string? ReadOnlyReason { get; set; }

    public void Flag(string flag, bool on) => _flags[flag] = on;

    public bool Has(string flag) => _flags.TryGetValue(flag, out var on) && on;

    public void Missing(string feature, DbaReasonCode code, string sentence, string? remedy = null) =>
        _features[feature] = DbaFlag.Missing(new DbaUnavailable(code, sentence, remedy, feature));

    public void Partial(string feature, DbaReasonCode code, string sentence, string? remedy = null)
    {
        var current = _features[feature];
        var missing = new List<DbaUnavailable>(current.Partial) { new(code, sentence, remedy, feature) };
        _features[feature] = new DbaSection<object>(current.Status == DbaStatus.Unavailable ? DbaStatus.Unavailable : DbaStatus.Partial, null, current.Unavailable, missing);
    }

    public void ServerCaptureMissing(DbaReasonCode code, string sentence, string? remedy = null) =>
        _serverCapture = DbaFlag.Missing(new DbaUnavailable(code, sentence, remedy, DbaFeatures.Recording));

    public void ServerCapturePartial(DbaReasonCode code, string sentence, string? remedy = null) =>
        _serverCapture = new DbaSection<object>(DbaStatus.Partial, null, null, [new DbaUnavailable(code, sentence, remedy, DbaFeatures.Recording)]);

    /// <summary>The maintenance feature follows the DDL answer.</summary>
    public DbaCapabilities Build()
    {
        if (CanWriteDdl == DbaWriteAbility.No)
            Missing(DbaFeatures.Maintenance, DbaReasonCode.ReadOnly, ReadOnlyReason ?? Ddl.DbaDdlRenderer.NoDdlPermissionReason);
        return new DbaCapabilities(_engine, Version, MajorVersion, Edition, _features, CanWriteDdl, ReadOnlyReason, _serverCapture, _flags);
    }

    /// <summary>
    /// Runs one optional sub-probe. A permission/feature refusal (<see cref="DbaErrorClassifier"/>)
    /// returns false; anything else propagates.
    /// </summary>
    public async Task<bool> TryAsync(DbaSession session, DbConnection conn, string sql, CancellationToken ct, Func<DbDataReader, Task>? read = null)
    {
        try
        {
            await using var cmd = session.Command(conn, sql);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (read is not null)
                await read(reader);
            return true;
        }
        catch (DbException ex) when (DbaErrorClassifier.TryUnavailable(ex, _engine, null, out _) || IsMissingObject(ex))
        {
            return false;
        }
    }

    // A sub-probe of an optional object (a view or table that does not exist on this version or build).
    private static bool IsMissingObject(DbException ex) => ex switch
    {
        Npgsql.PostgresException pg => pg.SqlState is "42P01" or "55000" or "42883",
        MySqlConnector.MySqlException my => (int)my.ErrorCode is 1146 or 1049,
        Microsoft.Data.Sqlite.SqliteException lite => lite.SqliteErrorCode == 1,
        Microsoft.Data.SqlClient.SqlException sql => sql.Number is 208 or 207,
        _ => false,
    };

    public static int Major(string version)
    {
        var dot = version.IndexOf('.');
        var head = dot < 0 ? version : version[..dot];
        return int.TryParse(head, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var major) ? major : 0;
    }
}
