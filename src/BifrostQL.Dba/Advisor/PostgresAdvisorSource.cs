using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Advisor;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice E
// replaces this file with the PostgreSQL implementation (spec 4).
public sealed class PostgresAdvisorSource : IDbaIndexAdvisorSource
{
    public Task<DbaSection<DbaIndexSuggestions>> SuggestAsync(DbaSession session, DbaIndexSuggestionsRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaIndexSuggestions>.NotImplemented(DbaFeatures.Advisor));
}
