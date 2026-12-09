using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Monitor;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice F
// replaces this file with the MySQL implementation (spec 4).
public sealed class MySqlMonitor : IDbaMonitor
{
    public Task<IReadOnlyDictionary<string, DbaSection<DbaMonitorData>>> SnapshotAsync(DbaSession session, DbaMonitorRequest request, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, DbaSection<DbaMonitorData>>>(
            request.Include.ToDictionary(name => name, _ => DbaSection<DbaMonitorData>.NotImplemented(DbaFeatures.Monitor), StringComparer.Ordinal));
}
