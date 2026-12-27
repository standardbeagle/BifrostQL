using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers.BulkBatch;
using BifrostQL.SqlServer;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// SQL Server connections that open with <c>SET NOCOUNT ON</c>, as every connection does on a server
/// whose <c>user options</c> hold it. Set per connection because the option is the whole server's.
/// </summary>
internal sealed class NoCountSqlServerFactory : IDbConnFactory
{
    private static readonly ConcurrentDictionary<string, bool> Marked = new();
    private readonly SqlServerDbConnFactory _inner;

    private NoCountSqlServerFactory(string connectionString) => _inner = new SqlServerDbConnFactory(connectionString);

    public static void Mark(string connectionString) => Marked[connectionString] = true;

    public static IDbConnFactory For(string connectionString)
        => Marked.ContainsKey(connectionString) ? new NoCountSqlServerFactory(connectionString) : new SqlServerDbConnFactory(connectionString);

    public ISqlDialect Dialect => _inner.Dialect;
    public ISchemaReader SchemaReader => _inner.SchemaReader;
    public ITypeMapper TypeMapper => _inner.TypeMapper;
    public IBulkBatchExecutor? BulkBatchExecutor => _inner.BulkBatchExecutor;
    public void ClearPool(DbConnection connection) => _inner.ClearPool(connection);
    public Task<string[]> ListDatabasesAsync(CancellationToken cancellationToken = default) => _inner.ListDatabasesAsync(cancellationToken);

    public DbConnection GetConnection()
    {
        var connection = _inner.GetConnection();
        connection.StateChange += (_, change) =>
        {
            if (change.CurrentState != ConnectionState.Open)
                return;
            using var command = connection.CreateCommand();
            command.CommandText = "SET NOCOUNT ON";
            command.ExecuteNonQuery();
        };
        return connection;
    }
}
