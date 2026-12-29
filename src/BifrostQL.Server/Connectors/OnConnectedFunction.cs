using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Server.Connectors
{
    /// <summary>
    /// The optional <c>OnConnectedFunction</c>: a SQL function BifrostQL calls with the connection id
    /// after a connect stores its secrets, in its own transaction, as the system. It may validate the
    /// connection (queue a test request, read the account) and set the row's <c>status</c> and
    /// <c>error</c>; the endpoint answers with what the row then says. It is called with the id only;
    /// it reads the row itself.
    /// </summary>
    internal static class OnConnectedFunction
    {
        internal static async Task CallAsync(IServiceProvider services, ConnectionStore store, string function, object id, CancellationToken ct)
        {
            var factory = store.ConnFactory;
            var d = factory.Dialect;
            var dot = function.IndexOf('.');
            var name = dot > 0 ? d.TableReference(function[..dot], function[(dot + 1)..]) : d.EscapeIdentifier(function);
            var (connection, transaction) = await WriteConnection.BeginAsync(factory, ct);
            await using var openConnection = connection;
            await using var openTransaction = transaction;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT {name}({d.ParameterPrefix}connection)";
            var parameter = command.CreateParameter();
            parameter.ParameterName = d.ParameterPrefix + "connection";
            parameter.Value = id;
            command.Parameters.Add(parameter);
            await command.ExecuteScalarAsync(ct);
            await transaction.CommitAsync(ct);
        }
    }
}
