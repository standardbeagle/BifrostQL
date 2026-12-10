using BifrostQL.Dba.DataTools.Finders.ProfileSql;
using BifrostQL.SqlServer;

namespace BifrostQL.Dba.DataTools.Finders;

/// <summary>The data-issue finders on this engine: <see cref="FindersCore"/> with its <see cref="FinderDialect"/>.</summary>
public sealed class SqlServerFinders() : FindersCore(new SqlServerFinderDialect(SqlServerDialect.Instance));
