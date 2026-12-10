using BifrostQL.Dba.DataTools.Finders.ProfileSql;
using BifrostQL.MySql;

namespace BifrostQL.Dba.DataTools.Finders;

/// <summary>The data-issue finders on this engine: <see cref="FindersCore"/> with its <see cref="FinderDialect"/>.</summary>
public sealed class MySqlFinders() : FindersCore(new MySqlFinderDialect(MySqlDialect.Instance));
