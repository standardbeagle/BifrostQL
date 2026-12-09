using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Catalog;

// Foundation stub: every method answers DbaUnavailable.NotImplemented until slice A
// replaces this file with the SQL Server implementation (spec 4).
public sealed class SqlServerCatalog : IDbaCatalog
{
    public Task<DbaSection<DbaTreePage>> TreeChildrenAsync(DbaSession session, DbaTreeChildrenRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaTreePage>.NotImplemented(DbaFeatures.Tree));

    public Task<DbaSection<DbaNodeDetail>> NodeDetailAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaNodeDetail>.NotImplemented(DbaFeatures.Tree));

    public Task<DbaSection<DbaExactCountResponse>> ExactCountAsync(DbaSession session, DbaNodeRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaExactCountResponse>.NotImplemented(DbaFeatures.ExactCount));

    public Task<DbaSection<DbaSpace>> SpaceAsync(DbaSession session, DbaSpaceRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaSpace>.NotImplemented(DbaFeatures.Space));
}
