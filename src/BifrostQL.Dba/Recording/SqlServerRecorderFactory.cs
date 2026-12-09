using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// SQL Server server capture through Extended Events (spec 2e): one ring_buffer session per
/// recording, named for this host, created with STARTUP_STATE = OFF (a server restart never
/// revives it) and, on SQL Server 2025+ / Azure SQL Database, MAX_DURATION as the server's own
/// backstop. <see cref="SweepAsync"/> (run by every capability probe) drops this host's sessions
/// that no live recording owns, stopped recording sessions from any host, and running ones from
/// any host older than the cap + 10 min, so a leaked session never outlives the next connection.
/// </summary>
public sealed class SqlServerRecorderFactory : IDbaRecorderFactory
{
    private readonly string _hostTag;

    public SqlServerRecorderFactory() : this(SqlServerXeSql.HostTag()) { }

    /// <summary>Tests give each fixture its own host tag, so one test's sweep never touches another's session.</summary>
    public SqlServerRecorderFactory(string hostTag)
    {
        if (hostTag.Length != 8 || !hostTag.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("A host tag is 8 lower-case hex characters.", nameof(hostTag));
        _hostTag = hostTag;
    }

    public string HostTag => _hostTag;

    public DbaSection<object> Availability(DbaSession session) => session.Capabilities.ServerCapture;

    public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) =>
        new SqlServerXeRecorder(session, request, recordingId, SqlServerXeSql.SessionName(_hostTag, recordingId));

    public async Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct)
    {
        if (session.Capabilities.ServerCapture.Status == DbaStatus.Unavailable)
            return DbaSweepResult.None;
        var scoped = session.Capabilities.Has(DbaCapabilityFlags.AzureSqlDatabase);
        var owned = new HashSet<string>(ownedServerSessions, StringComparer.Ordinal);
        var doomed = new List<string>();
        await using var conn = await session.OpenAsync(ct);
        await using (var cmd = session.Command(conn, SqlServerXeSql.ListSessions(scoped)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(0);
                var running = r.GetInt32(1) != 0;
                int? ageMinutes = r.IsDBNull(2) ? null : r.GetInt32(2);
                if (owned.Contains(name) || !SqlServerXeSql.IsOurs(name))
                    continue;
                if (SqlServerXeSql.IsHost(name, _hostTag) || !running || ageMinutes >= SqlServerXeSql.SweepAgeMinutes)
                    doomed.Add(name);
            }
        }

        var dropped = 0;
        foreach (var name in doomed)
        {
            try
            {
                await using var drop = session.Command(conn, SqlServerXeSql.Drop(name, scoped));
                DbaSession.Param(drop, "@name", name);
                await drop.ExecuteNonQueryAsync(ct);
                dropped++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Another bifrostui may have dropped it first, or the login lost the right.
                BifrostErrorSink.Handled(nameof(SqlServerRecorderFactory), $"sweep could not drop {LogText.Escape(name)}.", ex);
            }
        }
        return new DbaSweepResult(dropped, null);
    }
}
