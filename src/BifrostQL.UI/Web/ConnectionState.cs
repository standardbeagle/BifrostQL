using BifrostQL.Core.Model;
using BifrostQL.Server;

namespace BifrostQL.UI.Web
{
    /// <summary>The bound database: connection string and provider, always swapped together.</summary>
    /// <param name="ConnectionString">What the driver opens.</param>
    /// <param name="Provider">The database engine.</param>
    /// <param name="SavedObjectScope">
    /// Which database this is, for the saved objects listed on it
    /// (<see cref="ConnectionScopedSavedObjectStore"/>); null derives it from the connection
    /// string (<see cref="SavedObjectScopes.FromConnectionString"/>).
    /// </param>
    /// <param name="ProfileSchema">
    /// The quickstart schema whose bundled <c>&lt;schema&gt;.bifrost.json</c> profiles this
    /// connection serves, or null for none. Set by <see cref="ConnectionState.ActivateAsync"/>, so a
    /// later profile apply rebinds the same bundled set (<see cref="ProfileActivation.ApplyAsync"/>).
    /// </param>
    public sealed record ActiveConnection(string ConnectionString, BifrostDbProvider Provider, string? SavedObjectScope = null, string? ProfileSchema = null)
    {
        /// <summary>
        /// <paramref name="connection"/> with the identity its database already has. A SQLite
        /// quickstart file reopened by its path (Connect SQLite, a recent connection, the command
        /// line) is the database Quick Start made, so it takes the quickstart's saved-object scope
        /// and bundled profiles instead of a second identity of its own (H-53). Anything else, and
        /// a connection whose scope the caller set, is returned as it is.
        /// </summary>
        public static ActiveConnection Identify(ActiveConnection connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (connection.Provider != BifrostDbProvider.Sqlite || connection.SavedObjectScope is not null)
                return connection;
            string? source;
            try { source = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connection.ConnectionString).DataSource; }
            catch (ArgumentException) { return connection; }
            var schema = QuickstartSchemas.SchemaOfFile(source);
            return schema is null
                ? connection
                : connection with { SavedObjectScope = SavedObjectScopes.Quickstart(schema), ProfileSchema = connection.ProfileSchema ?? schema };
        }
    }

    /// <summary>
    /// Shared-by-reference holder for the host's active database connection. A single
    /// instance is created at startup and captured by the HTTP endpoints (which activate
    /// a connection via <c>/api/vault/connect</c> or the quickstart self-bind) and the native bridge handlers (which read it to run
    /// in-process SQL / schema queries).
    ///
    /// The connection string and provider live in one immutable <see cref="ActiveConnection"/>
    /// swapped atomically, so a reader takes one snapshot and can never pair a new
    /// connection string with the old provider. Activations are serialized: each one
    /// rebinds the BifrostQL options, the profile set and the schema cache as one step, so
    /// two concurrent connects cannot leave the snapshot and the options pointing at
    /// different databases.
    /// </summary>
    public sealed class ConnectionState
    {
        private ActiveConnection? _active;
        private ActiveConnection? _initial;
        private readonly SemaphoreSlim _activation = new(1, 1);
        private readonly List<Func<Task>> _onActivated = [];

        /// <summary>The active connection, or null when nothing is connected. Read once per use.</summary>
        public ActiveConnection? Active => Volatile.Read(ref _active);

        /// <summary>
        /// The BifrostQL setup options captured from <c>AddBifrostQL</c>, used to
        /// rebind the connection string/provider and reset the schema cache when a
        /// new connection is activated at runtime.
        /// </summary>
        public BifrostSetupOptions? Options { get; set; }

        /// <summary>Path to the encrypted vault file (from <c>--vault</c>), or null for the default.</summary>
        public string? VaultPath { get; set; }

        /// <summary>
        /// Runs <paramref name="action"/> on the active connection while no activation can run, so a
        /// profile rebind cannot interleave with a connect that swaps the database under it.
        /// </summary>
        internal async Task RunExclusiveAsync(Func<ActiveConnection, Task> action, CancellationToken ct)
        {
            await _activation.WaitAsync(ct);
            try
            {
                await action(RequireActive());
            }
            finally
            {
                _activation.Release();
            }
        }

        /// <summary>
        /// Registers <paramref name="callback"/> to run after every <see cref="ActivateAsync"/> swaps
        /// the connection (the Performance pane stops its recordings and forgets its capability cache
        /// and preview tokens). A callback that throws is logged and does not fail the activation.
        /// </summary>
        public void OnActivated(Func<Task> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            lock (_onActivated)
                _onActivated.Add(callback);
        }

        /// <summary>The active connection, or the bridge's "connect first" error.</summary>
        public ActiveConnection RequireActive() =>
            Active ?? throw new InvalidOperationException("No active database connection. Connect to a database first.");

        /// <summary>
        /// Binds the startup connection (the <c>bifrostui "&lt;connection&gt;"</c> argument) before
        /// the host builds its options, so there is nothing to rebind yet.
        /// </summary>
        public void SetInitial(string connectionString, BifrostDbProvider provider)
        {
            var initial = ActiveConnection.Identify(new ActiveConnection(connectionString, provider));
            Volatile.Write(ref _initial, initial);
            Volatile.Write(ref _active, initial);
        }

        /// <summary>
        /// Whether <paramref name="connection"/> (a snapshot of <see cref="Active"/>) is still the
        /// startup connection (the <c>bifrostui "&lt;connection&gt;"</c> argument), so a fresh window
        /// can open on it instead of the welcome screen. Any later activation replaces it, even
        /// with the same string.
        /// </summary>
        public bool IsStartupConnection(ActiveConnection? connection) =>
            connection is not null && ReferenceEquals(connection, Volatile.Read(ref _initial));

        /// <summary>
        /// Reads the active database's schema again, without reconnecting: a table made or altered
        /// in the SQL pane is invisible until this runs, because the schema is read once per
        /// connect. Rebinds the profiles (a reload also picks up a profile file edited on disk) and
        /// drops the cached schema, so the next request reads the database again. Serialized with
        /// activations, so it never reloads one database's schema onto another's connection.
        /// </summary>
        public Task ReloadSchemaAsync(IServiceProvider services, CancellationToken ct)
            => RunExclusiveAsync(async active =>
            {
                await ProfileActivation.RebindProfilesAsync(services, this, active, ct);
                Options?.ResetSchema(services);
            }, ct);

        /// <summary>
        /// Makes <paramref name="connection"/> the active database: swaps the snapshot, rebinds
        /// the BifrostQL options, rebinds profiles from <paramref name="profileSchema"/>'s bundled
        /// config (null clears them) and resets the schema cache.
        /// </summary>
        public async Task ActivateAsync(IServiceProvider services, ActiveConnection connection, string? profileSchema, CancellationToken ct)
        {
            await _activation.WaitAsync(ct);
            try
            {
                connection = ActiveConnection.Identify(connection with { ProfileSchema = profileSchema });
                Volatile.Write(ref _active, connection);
                Options?.BindConnectionString(connection.ConnectionString);
                Options?.BindProvider(connection.Provider.ToString().ToLowerInvariant());
                // Rebind profiles BEFORE ResetSchema, so the next schema rebuild picks up
                // the new profile set: the schema's bundled ones and the user's own for this database.
                await ProfileActivation.RebindProfilesAsync(services, this, connection, ct);
                Options?.ResetSchema(services);
                Func<Task>[] callbacks;
                lock (_onActivated)
                    callbacks = _onActivated.ToArray();
                foreach (var callback in callbacks)
                {
                    try
                    {
                        await callback();
                    }
                    catch (Exception ex)
                    {
                        BifrostQL.Core.Resolvers.BifrostErrorSink.Handled(nameof(ConnectionState), "an activation callback failed.", ex);
                    }
                }
            }
            finally
            {
                _activation.Release();
            }
        }
    }
}
