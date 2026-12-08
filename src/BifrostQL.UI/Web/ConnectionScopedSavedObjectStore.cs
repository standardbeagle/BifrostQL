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

        /// <summary>The partition for <paramref name="owner"/> on the active connection, or null when nothing is connected.</summary>
        private string? ScopedOwner(string owner)
        {
            SavedObjectOwner.Require(owner);
            var active = _state.Active;
            if (active is null)
                return null;
            var scope = active.SavedObjectScope ?? SavedObjectScopes.FromConnectionString(active.Provider, active.ConnectionString);
            var composed = $"saved-object-scope\no{owner.Length}:{owner}\ns{scope.Length}:{scope}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(composed))).ToLowerInvariant();
        }

        public async Task<IReadOnlyList<SavedObject>> ListAsync(string owner, SavedObjectType? type, CancellationToken cancellationToken = default)
        {
            var scoped = ScopedOwner(owner);
            var legacy = await _inner.ListAsync(owner, type, cancellationToken);
            if (scoped is null)
                return legacy;
            var own = await _inner.ListAsync(scoped, type, cancellationToken);
            var held = own.Select(o => (o.Type, o.Id)).ToHashSet();
            return own.Concat(legacy.Where(o => !held.Contains((o.Type, o.Id)))).ToList();
        }

        public async Task<SavedObject?> GetAsync(string owner, SavedObjectType type, string id, CancellationToken cancellationToken = default)
        {
            var scoped = ScopedOwner(owner);
            if (scoped is not null && await _inner.GetAsync(scoped, type, id, cancellationToken) is { } own)
                return own;
            return await _inner.GetAsync(owner, type, id, cancellationToken);
        }

        public async Task<SavedObject> PutAsync(string owner, SavedObject obj, CancellationToken cancellationToken = default)
        {
            var scoped = ScopedOwner(owner);
            if (scoped is null)
                return await _inner.PutAsync(owner, obj, cancellationToken);
            if (await _inner.GetAsync(scoped, obj.Type, obj.Id, cancellationToken) is null
                && await _inner.GetAsync(owner, obj.Type, obj.Id, cancellationToken) is { } legacy)
            {
                // An object from before the partition: the same version check, then it moves here.
                if (obj.Version != legacy.Version)
                    throw new SavedObjectVersionConflictException(obj.Type, obj.Id, obj.Version, legacy.Version);
                var moved = await _inner.PutAsync(scoped, obj with { Version = 0 }, cancellationToken);
                await _inner.DeleteAsync(owner, obj.Type, obj.Id, cancellationToken);
                return moved;
            }
            return await _inner.PutAsync(scoped, obj, cancellationToken);
        }

        public async Task DeleteAsync(string owner, SavedObjectType type, string id, CancellationToken cancellationToken = default)
        {
            var scoped = ScopedOwner(owner);
            if (scoped is not null)
                await _inner.DeleteAsync(scoped, type, id, cancellationToken);
            await _inner.DeleteAsync(owner, type, id, cancellationToken);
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
