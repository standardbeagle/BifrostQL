using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;

namespace BifrostQL.Dba;

/// <summary>
/// Everything engine-specific in the Performance pane, behind one record (spec 3.2). Handlers
/// and the frontend never branch on engine; they call these and render the sections that come
/// back. <see cref="DbaProviders.For"/> is the only engine switch.
/// </summary>
public sealed record DbaProvider(
    BifrostDbProvider Engine,
    ISqlDialect Dialect,
    IDbaProbe Probe,
    IDbaCatalog Catalog,
    IDbaIndexHealth IndexHealth,
    IDbaQueryStats QueryStats,
    IDbaPlanner Planner,
    IDbaRecorderFactory Recorders,
    IDbaMonitor Monitor,
    IDbaIndexAdvisorSource AdvisorSource,
    IDbaDdlRenderer Ddl,
    IDbaColumnSearch ColumnSearch,
    IDbaDataFinders Finders,
    IDbaSearch Search);
