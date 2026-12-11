using BifrostQL.Core.Model;
using Npgsql;

namespace BifrostQL.Ngsql;

/// <summary>
/// PostgreSQL <c>LISTEN</c> on a dedicated connection. The connection is opened unpooled so a
/// lost backend is never handed back to the pool, and it carries the application name
/// <see cref="ApplicationName"/> so an operator can find it in <c>pg_stat_activity</c>.
/// </summary>
public sealed class PostgresNotificationListener : IDbNotificationListener
{
    /// <summary>The <c>application_name</c> the listening connection reports.</summary>
    public const string ApplicationName = "bifrostql-schema-listener";

    private readonly string _connectionString;

    public PostgresNotificationListener(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    /// <summary>
    /// Two listeners are equal when they connect with the same connection string, so a schema
    /// reload (which builds a new connection factory, and with it a new listener, for the same
    /// database) keeps the running listen, while a switch to another database restarts it.
    /// </summary>
    public override bool Equals(object? obj)
        => obj is PostgresNotificationListener other
           && string.Equals(_connectionString, other._connectionString, StringComparison.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(_connectionString);

    /// <inheritdoc />
    public Task ListenAsync(
        string channel, Func<Task> onListening, Action onNotification, TimeSpan keepAlive,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onNotification);
        return ListenAsync(channel, onListening, _ => onNotification(), keepAlive, ApplicationName, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ListenAsync(
        string channel, Func<Task> onListening, Action<string> onPayload, TimeSpan keepAlive,
        string applicationName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(onListening);
        ArgumentNullException.ThrowIfNull(onPayload);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        var listen = PostgresDialect.Instance.ListenStatement(channel)!;

        var builder = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Pooling = false,
            ApplicationName = applicationName,
        };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        connection.Notification += (_, args) =>
        {
            if (string.Equals(args.Channel, channel, StringComparison.Ordinal))
                onPayload(args.Payload ?? string.Empty);
        };
        await connection.OpenAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(listen, connection))
            await command.ExecuteNonQueryAsync(cancellationToken);
        await onListening();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // WaitAsync returns false after keepAlive with nothing received; a round trip then
            // proves the backend is still there (a dead one throws, ending the listen).
            if (!await connection.WaitAsync(keepAlive, cancellationToken))
            {
                await using var ping = new NpgsqlCommand("SELECT 1", connection);
                await ping.ExecuteScalarAsync(cancellationToken);
            }
        }
    }
}
