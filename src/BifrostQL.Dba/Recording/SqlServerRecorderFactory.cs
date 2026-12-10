using BifrostQL.Core.Resolvers;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// SQL Server server capture through Extended Events (spec 2e): one ring_buffer session per
/// recording, named for this host, created with STARTUP_STATE = OFF (a server restart never
/// revives it) and, on SQL Server 2025+ / Azure SQL Database, MAX_DURATION as the server's own
/// backstop. Each session's name carries its host and its owning process
/// (<see cref="XeSessionOwner"/>). <see cref="SweepAsync"/> (run by every capability probe) drops
/// what <see cref="SqlServerXeSql.ShouldDrop"/> says: never a session a live process owns, so two
/// bifrostui windows of one user never end each other's recordings, but a session whose process is
/// gone, a stopped one from any host and a running one from any host older than the cap + 10 min,
/// so a leaked session never outlives the next connection.
/// </summary>
public sealed class SqlServerRecorderFactory : IDbaRecorderFactory
{
    private readonly string _hostTag;
    private readonly XeSessionOwner _owner;
    private readonly Func<XeSessionOwner, bool> _isAlive;

    public SqlServerRecorderFactory() : this(SqlServerXeSql.HostTag()) { }

    /// <summary>
    /// Tests give each fixture its own host tag, so one test's sweep never touches another's
    /// session, and an owner of their own (default: this process) to stand for another process.
    /// </summary>
    public SqlServerRecorderFactory(string hostTag, XeSessionOwner? owner = null, Func<XeSessionOwner, bool>? isAlive = null)
    {
        if (hostTag.Length != 8 || !hostTag.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("A host tag is 8 lower-case hex characters.", nameof(hostTag));
        _hostTag = hostTag;
        _owner = owner ?? XeSessionOwner.Current;
        _isAlive = isAlive ?? XeSessionOwner.IsAlive;
    }

    public string HostTag => _hostTag;

    public XeSessionOwner Owner => _owner;

    public DbaSection<object> Availability(DbaSession session) => session.Capabilities.ServerCapture;

    public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) =>
        new SqlServerXeRecorder(session, request, recordingId, SqlServerXeSql.SessionName(_hostTag, _owner, recordingId));

    public async Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct)
    {
        if (session.Capabilities.ServerCapture.Status == DbaStatus.Unavailable)
            return DbaSweepResult.None;
        var scoped = session.Capabilities.Has(DbaCapabilityFlags.AzureSqlDatabase);
        var owned = new HashSet<string>(ownedServerSessions, StringComparer.Ordinal);
        var liveHere = SqlServerXeSql.LiveInThisProcess();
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
                if (SqlServerXeSql.ShouldDrop(name, running, ageMinutes, owned, _hostTag, _owner, liveHere, _isAlive))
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
