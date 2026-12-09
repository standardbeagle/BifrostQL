using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.DataTools.ColumnSearch;

// Foundation-addendum stub: answers DbaUnavailable.NotImplemented until slice G fills it.
public sealed class SqlServerColumnSearch : IDbaColumnSearch
{
    public Task<DbaSection<DbaColumnSearchResult>> SearchAsync(DbaSession session, IDbModel model, DbaColumnSearchRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaColumnSearchResult>.NotImplemented(DbaFeatures.ColumnSearch));
}
