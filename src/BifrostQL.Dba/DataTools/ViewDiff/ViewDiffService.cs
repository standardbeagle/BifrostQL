using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.DataTools.ViewDiff;

// Foundation-addendum stub: answers DbaUnavailable.NotImplemented until slice G fills it.
public sealed class ViewDiffService
{
    private readonly IServiceProvider _services;

    public ViewDiffService(IServiceProvider services) => _services = services;

    public Task<DbaSection<DbaViewDiff>> DiffAsync(DbaSession session, IDbModel model, IDbTable table, DbaViewDiffRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaViewDiff>.NotImplemented(DbaFeatures.ViewDiff));
}
