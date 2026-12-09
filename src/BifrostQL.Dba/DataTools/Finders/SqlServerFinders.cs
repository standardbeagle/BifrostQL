using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.DataTools.Finders;

// Foundation-addendum stub: answers DbaUnavailable.NotImplemented until slice G fills it.
public sealed class SqlServerFinders : IDbaDataFinders
{
    public Task<DbaSection<DbaOrphans>> FindOrphansAsync(DbaSession session, IReadOnlyList<TableLinkDto> links, DbaFindOrphansRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaOrphans>.NotImplemented(DbaFeatures.DataFinders));

    public Task<DbaSection<DbaDuplicates>> FindDuplicatesAsync(DbaSession session, IDbTable table, IReadOnlyList<ColumnDto> columns, DbaFindDuplicatesRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaDuplicates>.NotImplemented(DbaFeatures.DataFinders));

    public Task<DbaSection<DbaTableProfile>> ProfileAsync(DbaSession session, IDbTable table, IReadOnlyList<ColumnDto> columns, DbaProfileColumnsRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaTableProfile>.NotImplemented(DbaFeatures.DataFinders));
}
