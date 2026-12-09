using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Session;

namespace BifrostQL.Dba.Recording;

/// <summary>
/// The recording half of the DDL renderer on PostgreSQL: the only recording write is the MySQL
/// history_long consumer toggle, so both of its actions are not applicable here.
/// </summary>
public sealed class PostgresRecordingDdl : IDbaDdlActions
{
    public Task<DbaSection<DbaDdlPlan>> RenderAsync(DbaSession session, DbaDdlPreviewRequest request, CancellationToken ct) =>
        Task.FromResult(DbaSection<DbaDdlPlan>.Missing(DbaUnavailable.NotApplicable(DbaFeatures.Recording, RecordingDdlText.MySqlOnly)));
}
