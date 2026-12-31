using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers.BulkBatch;
using BifrostQL.SqlServer;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// SQL Server connections that open with a statement of the test's: another user, or a session option.
/// </summary>
internal class SessionSqlServerFactory : IDbConnFactory
{
    private readonly SqlServerDbConnFactory _inner;
    private readonly string _onOpen;

    /// <summary>Runs before each connection is handed out: where a test lets another writer in.</summary>
    public Action? BeforeConnection { get; set; }

    public SessionSqlServerFactory(string connectionString, string onOpen)
    {
        _inner = new SqlServerDbConnFactory(connectionString);
        _onOpen = onOpen;
    }

    public ISqlDialect Dialect => _inner.Dialect;
    public ISchemaReader SchemaReader => _inner.SchemaReader;
    public ITypeMapper TypeMapper => _inner.TypeMapper;
    public IBulkBatchExecutor? BulkBatchExecutor => _inner.BulkBatchExecutor;
    public void ClearPool(DbConnection connection) => _inner.ClearPool(connection);
    public Task<string[]> ListDatabasesAsync(CancellationToken cancellationToken = default) => _inner.ListDatabasesAsync(cancellationToken);

    public DbConnection GetConnection()
    {
        BeforeConnection?.Invoke();
        var connection = _inner.GetConnection();
        connection.StateChange += (_, change) =>
        {
            if (change.CurrentState != ConnectionState.Open)
                return;
            using var command = connection.CreateCommand();
            command.CommandText = _onOpen;
            command.ExecuteNonQuery();
        };
        return connection;
    }
}

/// <summary>
/// SQL Server connections that open with <c>SET NOCOUNT ON</c>, as every connection does on a server
/// whose <c>user options</c> hold it. Set per connection because the option is the whole server's.
/// </summary>
internal sealed class NoCountSqlServerFactory(string connectionString) : SessionSqlServerFactory(connectionString, "SET NOCOUNT ON");
