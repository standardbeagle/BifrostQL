using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

// Foundation stub: answers DbaUnavailable.NotImplemented until slice D groups a recording's
// statements by fingerprint for the advisor (spec 4: D implements IDbaWorkloadSource, E consumes it).
public sealed class DbaWorkloadSource : IDbaWorkloadSource
{
    private readonly DbaRecorderRegistry _registry;

    public DbaWorkloadSource(DbaRecorderRegistry registry) => _registry = registry;

    /// <summary>The registry whose recordings this source reads.</summary>
    public DbaRecorderRegistry Registry => _registry;

    public Task<DbaSection<IReadOnlyList<DbaWorkloadStatement>>> GetWorkloadAsync(DbaSession session, string? recordingId, bool topQueries, CancellationToken ct) =>
        Task.FromResult(DbaSection<IReadOnlyList<DbaWorkloadStatement>>.NotImplemented(DbaFeatures.Recording));
}
