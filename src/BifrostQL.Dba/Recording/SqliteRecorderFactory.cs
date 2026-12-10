using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// SQLite has no server: it runs inside bifrostui, so a recording captures bifrostui's own
/// statements (api, console, builder) and nothing else. No server recorder is ever created.
/// </summary>
public sealed class SqliteRecorderFactory : IDbaRecorderFactory
{
    public const string InProcessOnlySentence = "SQLite runs inside bifrostui, so only bifrostui's own statements are recorded.";

    public DbaSection<object> Availability(DbaSession session) =>
        DbaFlag.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Recording, InProcessOnlySentence));

    public IDbaRecorder? Create(DbaSession session, DbaRecordingStartRequest request, string recordingId) => null;

    public Task<DbaSweepResult> SweepAsync(DbaSession session, IReadOnlyCollection<string> ownedServerSessions, CancellationToken ct) =>
        Task.FromResult(DbaSweepResult.None);
}
