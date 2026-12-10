using System.Runtime.CompilerServices;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;

namespace BifrostQL.Dba.Test.DataTools;

/// <summary>
/// Registers the four engines' connection factories the way the desktop host's Program does, so
/// the data-tools tests load a model (and build an API host) through the production resolver.
/// </summary>
internal static class ProviderRegistration
{
    [ModuleInitializer]
    internal static void RegisterEngines()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }
}
