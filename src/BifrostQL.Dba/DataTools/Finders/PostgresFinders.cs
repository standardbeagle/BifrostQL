using BifrostQL.Dba.DataTools.Finders.ProfileSql;
using BifrostQL.Ngsql;

namespace BifrostQL.Dba.DataTools.Finders;

/// <summary>The data-issue finders on this engine: <see cref="FindersCore"/> with its <see cref="FinderDialect"/>.</summary>
public sealed class PostgresFinders() : FindersCore(new PostgresFinderDialect(PostgresDialect.Instance));
