using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Probe;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Queries;

/// <summary>
/// SQLite keeps no server statistics (spec 1.4), so its only source is a recording of what
/// bifrostui itself ran, grouped by fingerprint; any other source answers from it with a note.
/// A recorded statement's plan is <c>EXPLAIN QUERY PLAN</c> of its text.
/// </summary>
public sealed class SqliteQueryStats : IDbaQueryStats
{
    private static readonly IReadOnlyList<DbaChoice> Sources = [TopQueryShape.RecordingChoice];

    public async Task<DbaSection<DbaTopQueries>> TopQueriesAsync(DbaSession session, DbaTopQueriesRequest request, CancellationToken ct)
    {
        var answer = await TopQueryShape.RecordedAsync(session, request, Sources, ct);
        if (request.Source == "recording" || answer.Data is null)
            return answer;
        var notes = new List<DbaUnavailable>(answer.Partial) { DbaUnavailable.NotApplicable(DbaFeatures.TopQueries, SqliteProbe.NoServerStatistics) };
        return DbaSection<DbaTopQueries>.PartialOf(answer.Data, notes);
    }

    public Task<DbaSection<DbaQueryDetail>> QueryDetailAsync(DbaSession session, DbaQueryDetailRequest request, CancellationToken ct) =>
        TopQueryShape.RecordedDetailAsync(session, request.QueryRef, ct);

    public Task<DbaSection<DbaPlanResult>> StoredPlanAsync(DbaSession session, string planRef, CancellationToken ct) =>
        TopQueryShape.RecordedPlanAsync(session, planRef, ct);
}
