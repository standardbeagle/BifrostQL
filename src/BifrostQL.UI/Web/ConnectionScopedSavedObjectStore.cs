using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.SavedObjects;
using BifrostQL.Core.Model;
using Microsoft.Data.Sqlite;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// The desktop host's saved-object store, partitioned by the database that is connected.
    ///
    /// <para>One bifrostui process connects to many databases over its life, and the file store
    /// beside the vault is one directory, so a query saved on SQL Server (naming <c>dbo.orders</c>)
    /// was listed, and opened, on MySQL (R2-06). Every saved-object kind (queries, charts, pivots,
    /// dashboards, reports, forms) goes through this one seam, so each is listed only on the
    /// database it was saved on.</para>
    ///
    /// <para>The partition is the caller's owner token hashed with the connection's
    /// <see cref="ActiveConnection.SavedObjectScope"/>: still a 64-hex token, so the inner store's
    /// owner validation and isolation hold unchanged. With nothing connected the owner is used as
    /// it is.</para>
    ///
    /// <para>Objects saved before the partition existed sit in the bare owner partition and name no
    /// database. They stay listed on every connection, as they were, and the next save or delete
    /// of one files it under (or removes it from) the connection it is made on.</para>
    /// </summary>
    public sealed class ConnectionScopedSavedObjectStore : ISavedObjectStore
    {
        private readonly ISavedObjectStore _inner;
        private readonly ConnectionState _state;

        public ConnectionScopedSavedObjectStore(ISavedObjectStore inner, ConnectionState state)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _state = state ?? throw new ArgumentNullException(nameof(state));
        }

        /// <summary>
        /// The partitions for <paramref name="owner"/> on the active connection, the one new saves go
        /// to first; empty when nothing is connected. A quickstart file has a second, older
        /// partition: before H-53 one reopened by its path was scoped by that path. Its objects are
        /// listed here too and move to the first partition on their next save.
        /// </summary>
        private IReadOnlyList<string> ScopedOwners(string owner)
        {
            SavedObjectOwner.Require(owner);
            var active = _state.Active;
            if (active is null)
                return Array.Empty<string>();
            var scope = active.SavedObjectScope ?? SavedObjectScopes.FromConnectionString(active.Provider, active.ConnectionString);
            var scopes = new List<string> { Partition(owner, scope) };
            if (SavedObjectScopes.FormerScope(active) is { } former && former != scope)
                scopes.Add(Partition(owner, former));
            return scopes;
        }

        private static string Partition(string owner, string scope)
        {
            var composed = $"saved-object-scope\no{owner.Length}:{owner}\ns{scope.Length}:{scope}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(composed))).ToLowerInvariant();
        }

        // The partitions to read, in precedence order: the connection's, its former one, then the
        // bare owner (objects saved before partitions existed).
        private IReadOnlyList<string> ReadOrder(string owner) => ScopedOwners(owner).Append(owner).ToList();

        public async Task<IReadOnlyList<SavedObject>> ListAsync(string owner, SavedObjectType? type, CancellationToken cancellationToken = default)
        {
            var result = new List<SavedObject>();
            var held = new HashSet<(SavedObjectType, string)>();
            foreach (var partition in ReadOrder(owner))
            {
                foreach (var obj in await _inner.ListAsync(partition, type, cancellationToken))
                {
                    if (held.Add((obj.Type, obj.Id)))
                        result.Add(obj);
                }
            }
            return result;
        }

        public async Task<SavedObject?> GetAsync(string owner, SavedObjectType type, string id, CancellationToken cancellationToken = default)
        {
            foreach (var partition in ReadOrder(owner))
            {
                if (await _inner.GetAsync(partition, type, id, cancellationToken) is { } found)
                    return found;
            }
            return null;
        }

        public async Task<SavedObject> PutAsync(string owner, SavedObject obj, CancellationToken cancellationToken = default)
        {
            var order = ReadOrder(owner);
            var target = order[0];
            if (target == owner)
                return await _inner.PutAsync(owner, obj, cancellationToken);
            if (await _inner.GetAsync(target, obj.Type, obj.Id, cancellationToken) is null)
            {
                foreach (var older in order.Skip(1))
                {
                    if (await _inner.GetAsync(older, obj.Type, obj.Id, cancellationToken) is not { } legacy)
                        continue;
                    // An object from an older partition: the same version check, then it moves here.
                    if (obj.Version != legacy.Version)
                        throw new SavedObjectVersionConflictException(obj.Type, obj.Id, obj.Version, legacy.Version);
                    var moved = await _inner.PutAsync(target, obj with { Version = 0 }, cancellationToken);
                    await _inner.DeleteAsync(older, obj.Type, obj.Id, cancellationToken);
                    return moved;
                }
            }
            return await _inner.PutAsync(target, obj, cancellationToken);
        }

        public async Task DeleteAsync(string owner, SavedObjectType type, string id, CancellationToken cancellationToken = default)
        {
            foreach (var partition in ReadOrder(owner))
                await _inner.DeleteAsync(partition, type, id, cancellationToken);
        }
    }

    /// <summary>The saved-object scope of a connection: which database it is, never how it signs in.</summary>
    public static class SavedObjectScopes
    {
        /// <summary>
        /// A quickstart database: each run makes a fresh timestamped file of the same schema, so
        /// the schema, not the file, is the identity its saved objects follow.
        /// </summary>
        public static string Quickstart(string schema) => $"quickstart|{schema}";

        /// <summary>
        /// A vault entry, from its declared endpoint rather than the connection string it builds:
        /// an SSH entry dials a fresh local port each time, and the password can change.
        /// </summary>
        public static string Vault(string provider, string host, int port, string? database, string? sshHost, int? sshPort)
            => $"server|{provider.ToLowerInvariant()}|{host.Trim().ToLowerInvariant()}|{port}|{database}"
               + (sshHost is null ? "" : $"|ssh|{sshHost.Trim().ToLowerInvariant()}|{sshPort}");

        /// <summary>
        /// The scope <paramref name="connection"/> had before it was identified as a quickstart
        /// (<see cref="ActiveConnection.Identify"/>): its file path. Null for every other connection.
        /// Saved objects and profiles filed under it are still this database's.
        /// </summary>
        public static string? FormerScope(ActiveConnection connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            if (connection.Provider != BifrostDbProvider.Sqlite
                || connection.SavedObjectScope is null
                || !connection.SavedObjectScope.StartsWith("quickstart|", StringComparison.Ordinal))
                return null;
            return FromConnectionString(connection.Provider, connection.ConnectionString);
        }

        /// <summary>
        /// Any other connection: SQLite by its full file path, a server by its connection string
        /// with the credentials left out (so a new password or another login to the same database
        /// keeps its saved objects).
        /// </summary>
        public static string FromConnectionString(BifrostDbProvider provider, string connectionString)
        {
            if (provider == BifrostDbProvider.Sqlite)
            {
                var source = new SqliteConnectionStringBuilder(connectionString).DataSource;
                var path = string.IsNullOrEmpty(source) || source == ":memory:" ? source : Path.GetFullPath(source);
                return $"sqlite|{path}";
            }
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            var parts = builder.Keys.Cast<string>()
                .Where(key => !CredentialKeys.Contains(key))
                .Select(key => $"{key.ToLowerInvariant()}={builder[key]}")
                .Order(StringComparer.Ordinal);
            return $"{provider.ToString().ToLowerInvariant()}|{string.Join(';', parts)}";
        }

        private static readonly HashSet<string> CredentialKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "password", "pwd", "user id", "uid", "user", "username", "user name",
        };
    }
}
