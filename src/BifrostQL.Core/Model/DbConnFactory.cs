using System.Collections.Concurrent;
using System.Data.Common;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Model
{
    /// <summary>
    /// Supported database providers for BifrostQL.
    /// </summary>
    public enum BifrostDbProvider
    {
        SqlServer,
        PostgreSql,
        MySql,
        Sqlite
    }

    /// <summary>
    /// Factory interface that provides database-specific components for BifrostQL.
    /// Each database dialect (SQL Server, PostgreSQL, MySQL, SQLite) has its own
    /// implementation that wires together the connection, SQL dialect, schema reader,
    /// and type mapper for that database.
    /// </summary>
    public interface IDbConnFactory
    {
        /// <summary>
        /// Creates and returns a new, unopened database connection.
        /// The caller is responsible for opening and disposing the connection.
        /// </summary>
        /// <returns>A new <see cref="DbConnection"/> configured with the factory's connection string.</returns>
        DbConnection GetConnection();

        /// <summary>
        /// Drops the pool <paramref name="connection"/> came from, so that the next
        /// <see cref="GetConnection"/> opens a new session. Called when that connection proved dead
        /// before a write started: whatever ended it has usually ended the pool's idle connections
        /// too. Connections in use stay usable and are closed when they are returned. The default
        /// does nothing, and the write's one retry may then draw another dead connection.
        /// </summary>
        void ClearPool(DbConnection connection) { }

        /// <summary>
        /// The SQL dialect for generating database-specific SQL syntax
        /// (identifier escaping, pagination, LIKE patterns).
        /// </summary>
        ISqlDialect Dialect { get; }

        /// <summary>
        /// The schema reader for loading table, column, and constraint metadata
        /// from the database's system catalog or information schema.
        /// </summary>
        ISchemaReader SchemaReader { get; }

        /// <summary>
        /// The type mapper for converting database-specific data types to GraphQL types.
        /// </summary>
        ITypeMapper TypeMapper { get; }

        /// <summary>
        /// Lists the databases available on the server.
        /// Returns an empty array for providers that don't support enumeration (e.g., SQLite).
        /// The implementation connects to a system database to enumerate available databases.
        /// </summary>
        Task<string[]> ListDatabasesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Array.Empty<string>());

        /// <summary>
        /// The dialect's set-based batch capability, or null when the provider has none —
        /// null keeps every batch on the per-row pipeline, so the bulk fast path is
        /// strictly opt-in per provider.
        /// </summary>
        Resolvers.BulkBatch.IBulkBatchExecutor? BulkBatchExecutor => null;

        /// <summary>
        /// The provider's notification listener (PostgreSQL <c>LISTEN</c>), or null when the
        /// database has no notification channels. The schema reload channel
        /// (<c>schema-reload-channel</c>) listens through it.
        /// </summary>
        IDbNotificationListener? NotificationListener => null;
    }

    /// <summary>
    /// Waits for notifications on a database channel over a dedicated connection.
    /// <para>Implementations override <see cref="object.Equals(object)"/> so that two listeners
    /// for the same database are equal: the schema reload listener keeps a running listen when a
    /// reload publishes an equal listener, and restarts it on the new listener otherwise (the
    /// endpoint now reads another database). Reference equality restarts the listen on every
    /// reload.</para>
    /// </summary>
    public interface IDbNotificationListener
    {
        /// <summary>
        /// Opens a dedicated, unpooled connection, subscribes it to <paramref name="channel"/>,
        /// awaits <paramref name="onListening"/> once the subscription is in place, then calls
        /// <paramref name="onNotification"/> for every notification on the channel. Runs until
        /// <paramref name="cancellationToken"/> is cancelled (throws
        /// <see cref="OperationCanceledException"/>) or the connection is lost (throws the
        /// driver's exception). A notification sent while no connection is listening is lost; the
        /// caller decides what to do after it reconnects. Every <paramref name="keepAlive"/> of
        /// silence the connection is probed, so a peer that vanished without closing the socket is
        /// noticed.
        /// </summary>
        /// <param name="channel">A channel name already validated as a plain identifier.</param>
        /// <param name="onListening">Called once per connection, after the subscription.</param>
        /// <param name="onNotification">Called per notification; must not block.</param>
        /// <param name="keepAlive">Longest silence before the connection is probed.</param>
        /// <param name="cancellationToken">Stops listening and closes the connection.</param>
        Task ListenAsync(
            string channel, Func<Task> onListening, Action onNotification, TimeSpan keepAlive,
            CancellationToken cancellationToken);

        /// <summary>
        /// As <see cref="ListenAsync(string, Func{Task}, Action, TimeSpan, CancellationToken)"/>, but
        /// hands each notification's payload to <paramref name="onPayload"/> (an empty string when the
        /// notification carried none), and reports <paramref name="applicationName"/> on the listening
        /// connection so an operator can tell this listen from others. Inbound hooks' awaited
        /// <c>function</c> calls wait on it. A listener that cannot deliver payloads throws
        /// <see cref="NotSupportedException"/>.
        /// </summary>
        /// <param name="channel">A channel name already validated as a plain identifier.</param>
        /// <param name="onListening">Called once per connection, after the subscription.</param>
        /// <param name="onPayload">Called per notification with its payload; must not block.</param>
        /// <param name="keepAlive">Longest silence before the connection is probed.</param>
        /// <param name="applicationName">The name the listening connection reports.</param>
        /// <param name="cancellationToken">Stops listening and closes the connection.</param>
        Task ListenAsync(
            string channel, Func<Task> onListening, Action<string> onPayload, TimeSpan keepAlive,
            string applicationName, CancellationToken cancellationToken)
            => throw new NotSupportedException("This notification listener does not deliver payloads.");
    }

    /// <summary>
    /// Resolves the appropriate <see cref="IDbConnFactory"/> for a connection string,
    /// either by explicit provider selection or by auto-detecting the database type
    /// from connection string patterns.
    /// </summary>
    /// <summary>
    /// One set of provider factory registrations. <see cref="DbConnFactoryResolver"/> routes through
    /// a single process-wide instance; a test builds its own instance instead of replacing a
    /// provider in the shared one, which every other test in the process reads.
    /// </summary>
    internal sealed class DbConnFactoryRegistry
    {
        private readonly ConcurrentDictionary<BifrostDbProvider, Func<string, IDbConnFactory>> _registry = new();

        public void Register(BifrostDbProvider provider, Func<string, IDbConnFactory> factoryCreator)
        {
            ArgumentNullException.ThrowIfNull(factoryCreator);
            _registry[provider] = factoryCreator;
        }

        public IReadOnlyCollection<BifrostDbProvider> GetRegisteredProviders() => _registry.Keys.ToArray();

        public IDbConnFactory Create(string connectionString, BifrostDbProvider? provider = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            var resolvedProvider = provider ?? DbConnFactoryResolver.DetectProvider(connectionString);

            if (_registry.TryGetValue(resolvedProvider, out var creator))
                return creator(connectionString);

            throw new InvalidOperationException(
                $"No factory registered for provider '{resolvedProvider}'. " +
                $"Add a reference to the appropriate BifrostQL dialect package " +
                $"(e.g., BifrostQL.SqlServer, BifrostQL.Ngsql, BifrostQL.MySql, BifrostQL.Sqlite).");
        }
    }

    /// <summary>
    /// Resolves the appropriate <see cref="IDbConnFactory"/> for a connection string,
    /// either by explicit provider selection or by auto-detecting the database type
    /// from connection string patterns.
    /// </summary>
    public static class DbConnFactoryResolver
    {
        private static readonly DbConnFactoryRegistry Default = new();

        /// <summary>
        /// Registers a factory creator for a specific database provider.
        /// Dialect packages call this at startup to make themselves available for auto-detection.
        /// </summary>
        /// <remarks>
        /// The registrations are process-wide. A test that needs a fake factory takes it through
        /// the code under test's own seam, never by replacing a provider here.
        /// </remarks>
        public static void Register(BifrostDbProvider provider, Func<string, IDbConnFactory> factoryCreator)
            => Default.Register(provider, factoryCreator);

        /// <summary>
        /// Returns the set of providers that have been explicitly registered via <see cref="Register"/>.
        /// </summary>
        public static IReadOnlyCollection<BifrostDbProvider> GetRegisteredProviders()
            => Default.GetRegisteredProviders();

        /// <summary>
        /// Creates an <see cref="IDbConnFactory"/> for the given connection string.
        /// If <paramref name="provider"/> is specified, uses that provider directly.
        /// Otherwise, auto-detects the provider from connection string patterns.
        /// The resolved provider must have been registered via <see cref="Register"/>
        /// (dialect packages register themselves at startup); Core carries no
        /// built-in provider fallback.
        /// </summary>
        public static IDbConnFactory Create(string connectionString, BifrostDbProvider? provider = null)
            => Default.Create(connectionString, provider);

        /// <summary>
        /// Detects the database provider from connection string patterns.
        /// </summary>
        /// <remarks>
        /// Detection rules:
        /// <list type="bullet">
        /// <item>"Data Source=*.db", "Data Source=:memory:", "Data Source=file:..." (a SQLite URI) or "Filename=" -> SQLite</item>
        /// <item>"Host=" or "Username=" (PostgreSQL-style keys) -> PostgreSQL</item>
        /// <item>"Uid=", "Port=" or "SslMode=" (MySQL-style keys) -> MySQL</item>
        /// <item>"Server=" (port as "host,1433"), "Data Source=", "Initial Catalog=", "Trusted_Connection=" and other SQL Server keys -> SQL Server</item>
        /// </list>
        /// </remarks>
        public static BifrostDbProvider DetectProvider(string connectionString)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

            if (IsSqlite(connectionString))
                return BifrostDbProvider.Sqlite;

            if (IsPostgreSql(connectionString))
                return BifrostDbProvider.PostgreSql;

            if (IsMySql(connectionString))
                return BifrostDbProvider.MySql;

            if (IsSqlServer(connectionString))
                return BifrostDbProvider.SqlServer;

            // Fail fast rather than silently assuming SQL Server: an unrecognized
            // connection string routed to the wrong provider produces a confusing
            // downstream failure. Callers who know the provider can pass it explicitly.
            throw new ArgumentException(
                $"Could not detect a database provider from the connection string. " +
                $"Pass the provider explicitly (sqlserver, postgresql, mysql, sqlite) " +
                $"or use a connection string with recognizable keys.",
                nameof(connectionString));
        }

        private static bool IsSqlServer(string connectionString)
        {
            var parts = ParseConnectionStringParts(connectionString);

            // By this point SQLite, PostgreSQL, and MySQL have been ruled out, so a
            // "Server=" or "Data Source=" endpoint is SQL Server. The remaining keys
            // are SQL Server-specific and disambiguate credential-only strings.
            return parts.ContainsKey("server")
                || parts.ContainsKey("data source")
                || parts.ContainsKey("initial catalog")
                || parts.ContainsKey("integrated security")
                || parts.ContainsKey("trusted_connection")
                || parts.ContainsKey("trustservercertificate")
                || parts.ContainsKey("user id");
        }

        /// <summary>
        /// Parses a provider name string into a <see cref="BifrostDbProvider"/>.
        /// Accepts case-insensitive values: "sqlserver", "postgresql", "postgres", "mysql", "sqlite".
        /// </summary>
        public static BifrostDbProvider ParseProviderName(string providerName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

            return StringNormalizer.Normalize(providerName) switch
            {
                "sqlserver" or "mssql" => BifrostDbProvider.SqlServer,
                "postgresql" or "postgres" or "npgsql" or "pgsql" => BifrostDbProvider.PostgreSql,
                "mysql" or "mariadb" => BifrostDbProvider.MySql,
                "sqlite" => BifrostDbProvider.Sqlite,
                _ => throw new ArgumentException(
                    $"Unknown provider '{providerName}'. " +
                    $"Supported values: sqlserver, postgresql, postgres, mysql, mariadb, sqlite.",
                    nameof(providerName))
            };
        }

        private static bool IsSqlite(string connectionString)
        {
            var parts = ParseConnectionStringParts(connectionString);

            // SQLite uses "Data Source=file.db" or "Data Source=:memory:" or "Filename="
            if (parts.TryGetValue("filename", out _))
                return true;

            if (parts.TryGetValue("data source", out var dataSource))
            {
                // A path with a space or an "=" arrives quoted from a connection string builder.
                dataSource = dataSource.Trim('"', '\'');
                if (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (dataSource.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                    dataSource.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
                    dataSource.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // "Mode=Memory" is SQLite-specific, but only in company of a file/data
            // source — a bare "Mode=" must not hijack another provider's string.
            if (parts.ContainsKey("mode") &&
                (parts.ContainsKey("data source") || parts.ContainsKey("filename")))
                return true;

            return false;
        }

        private static bool IsPostgreSql(string connectionString)
        {
            var parts = ParseConnectionStringParts(connectionString);

            // PostgreSQL uses "Host=" and "Username=" (not "User Id=" like SQL Server)
            if (parts.ContainsKey("host") && !parts.ContainsKey("data source"))
                return true;

            // "Username=" is PostgreSQL-specific (SQL Server uses "User Id=")
            if (parts.ContainsKey("username"))
                return true;

            return false;
        }

        private static bool IsMySql(string connectionString)
        {
            var parts = ParseConnectionStringParts(connectionString);

            // MySQL uses "Uid=" (not "User Id=")
            if (parts.ContainsKey("uid"))
                return true;

            // MySQL uses "Pwd=" (not "Password=" typically, though both work)
            if (parts.ContainsKey("pwd") && !parts.ContainsKey("user id"))
                return true;

            // A separate "Port=" key is MySQL once SQLite and PostgreSQL are ruled out:
            // SqlClient has no Port keyword (it takes the port as "Server=host,1433"), so
            // the documented "Server=...;Port=3306;User=...;Password=..." shape is not SQL Server.
            if (parts.ContainsKey("port"))
                return true;

            // "SslMode=" combined with "Server=" but no "Initial Catalog=" or "Database=" with
            // SQL Server-style Data Source is likely MySQL
            if (parts.ContainsKey("sslmode") && parts.ContainsKey("server") && !parts.ContainsKey("initial catalog"))
            {
                // Could be MySQL; check for port 3306
                if (parts.TryGetValue("port", out var port) && port == "3306")
                    return true;
                // Server with SslMode but no Host (which would be PG) suggests MySQL
                if (!parts.ContainsKey("host"))
                    return true;
            }

            return false;
        }

        internal static Dictionary<string, string> ParseConnectionStringParts(string connectionString)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var eqIndex = part.IndexOf('=');
                if (eqIndex <= 0) continue;
                var key = part[..eqIndex].Trim();
                var value = part[(eqIndex + 1)..].Trim();
                result[key] = value;
            }
            return result;
        }
    }
}
