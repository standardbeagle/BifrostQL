using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice D
// replaces this file with the SQL Server implementation (spec 4).
public sealed class SqlServerRecorderFactory : IDbaRecorderFactory
{
    public DbaSection<object> Availability(DbaSession session) => DbaSection<object>.NotImplemented(DbaFeatures.Recording);

    public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) => null;

    public Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct) =>
        Task.FromResult(DbaSweepResult.None);
}
