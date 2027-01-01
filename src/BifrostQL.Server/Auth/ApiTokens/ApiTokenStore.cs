using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Server.Auth.ApiTokens
{
    /// <summary>A token row joined to its person, as the lookup read it.</summary>
    internal sealed record ApiTokenRow(
        object Id, object PersonId, bool ReadOnly, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt,
        DateTimeOffset? LastUsedAt, byte[] StoredHash, string? Subject, string? Email);

    /// <summary>
    /// The token secret: how a token is minted, what is stored for it, and how a presented one is
    /// matched. A token is <c>&lt;Prefix&gt;&lt;43 base62 characters&gt;</c> (256 bits from the
    /// system CSPRNG). Only its SHA-256 is stored; the plaintext is shown once, at mint. A token
    /// carries 256 bits of entropy, so an unsalted fast hash is the right shape (a slow, salted
    /// hash protects low-entropy passwords and would make every API call pay for it), and a lookup
    /// by hash leaks nothing an attacker can steer: the index is searched with the digest, never
    /// with bytes they choose.
    /// </summary>
    internal static class ApiTokenSecret
    {
        private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

        /// <summary>Random characters after the prefix: 43 base62 characters hold 256 bits.</summary>
        public const int RandomLength = 43;

        /// <summary>Characters of the random part kept in <c>token_prefix</c>, so a list can tell tokens apart.</summary>
        public const int DisplayLength = 4;

        /// <summary>A new token for <paramref name="prefix"/>.</summary>
        public static string Mint(string prefix) => prefix + RandomNumberGenerator.GetString(Base62, RandomLength);

        /// <summary>The stored digest of <paramref name="token"/>: SHA-256 of its UTF-8 bytes.</summary>
        public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

        /// <summary>What <c>token_prefix</c> holds: the prefix and the first few random characters.</summary>
        public static string Display(string token, string prefix) => token[..(prefix.Length + DisplayLength)];

        /// <summary>
        /// Whether <paramref name="token"/> has this deployment's shape: the prefix, then exactly
        /// <see cref="RandomLength"/> base62 characters. Anything else is refused before the database is asked.
        /// </summary>
        public static bool IsWellFormed(string token, string prefix)
        {
            if (token.Length != prefix.Length + RandomLength || !token.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            for (var i = prefix.Length; i < token.Length; i++)
            {
                if (!char.IsAsciiLetterOrDigit(token[i]))
                    return false;
            }
            return true;
        }

        /// <summary>Compares two digests in time independent of where they differ.</summary>
        public static bool Matches(byte[] stored, byte[] presented)
            => stored.Length == presented.Length && CryptographicOperations.FixedTimeEquals(stored, presented);
    }

    /// <summary>
    /// The SQL side of API tokens, built from the served model so every identifier is a real,
    /// dialect-quoted column: the lookup by digest (joined to the person), the once-a-minute
    /// <c>last_used_at</c> stamp, and the table the mint endpoint writes. Nothing is cached across
    /// requests: a revoked, expired or deleted token is refused on the very next call.
    /// </summary>
    internal sealed class ApiTokenStore
    {
        /// <summary>The columns the token table must have; the names are the feature's contract.</summary>
        internal static readonly string[] RequiredColumns =
            { "person_id", "name", "token_prefix", "token_hash", "read_only", "expires_at", "revoked_at", "last_used_at" };

        /// <summary>How often <c>last_used_at</c> is written for one token, at most.</summary>
        internal static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

        private readonly IDbConnFactory _connFactory;
        private readonly string _lookupSql;
        private readonly string _liveSql;
        private readonly string _touchSql;
        private readonly bool _hashIsText;
        private readonly string _p;

        private ApiTokenStore(IDbModel model, IDbConnFactory connFactory, IDbTable table, IDbTable people,
            ColumnDto peopleKey, ApiTokenSettings settings)
        {
            _connFactory = connFactory;
            Model = model;
            Table = table;
            var d = connFactory.Dialect;
            _p = d.ParameterPrefix;
            string T(string c) => "t." + d.EscapeIdentifier(c);
            string P(string c) => "p." + d.EscapeIdentifier(c);
            var id = table.KeyColumns.Single().ColumnName;
            _hashIsText = IsText(table.ColumnLookup["token_hash"]);
            _lookupSql =
                $"SELECT {T(id)}, {T("person_id")}, {T("read_only")}, {T("expires_at")}, {T("revoked_at")}, " +
                $"{T("last_used_at")}, {T("token_hash")}, {P(settings.SubjectColumn)}, {P(settings.EmailColumn)} " +
                $"FROM {d.TableReference(table.TableSchema, table.DbName)} t " +
                $"JOIN {d.TableReference(people.TableSchema, people.DbName)} p ON {P(peopleKey.ColumnName)} = {T("person_id")} " +
                $"WHERE {T("token_hash")} = {_p}hash";
            _liveSql =
                $"SELECT {T("revoked_at")}, {T("expires_at")} FROM {d.TableReference(table.TableSchema, table.DbName)} t " +
                $"WHERE {T(id)} = {_p}id";
            _touchSql =
                $"UPDATE {d.TableReference(table.TableSchema, table.DbName)} SET {d.EscapeIdentifier("last_used_at")} = {_p}now " +
                $"WHERE {d.EscapeIdentifier(id)} = {_p}id AND ({d.EscapeIdentifier("last_used_at")} IS NULL " +
                $"OR {d.EscapeIdentifier("last_used_at")} < {_p}cutoff)";
        }

        /// <summary>The served model the store was built from.</summary>
        public IDbModel Model { get; }

        /// <summary>The token table.</summary>
        public IDbTable Table { get; }

        /// <summary>The endpoint path the store's model is served under (null: the single endpoint).</summary>
        public string? Endpoint { get; private init; }

        /// <summary>
        /// Builds the store for the endpoint <paramref name="settings"/> names. A model that lacks the
        /// table or a column the feature needs is a server fault: the caller is refused, the detail logged.
        /// </summary>
        public static async Task<ApiTokenStore> ResolveAsync(IServiceProvider services, ApiTokenSettings settings)
        {
            var cache = services.GetRequiredService<PathCache<Inputs>>();
            var endpoint = settings.Endpoint?.ToLowerInvariant();
            Inputs inputs;
            if (endpoint is not null)
                inputs = cache.HasPath(endpoint) ? await cache.GetValueAsync(endpoint)
                    : throw Fault($"ApiTokens:Endpoint '{endpoint}' is not a registered GraphQL endpoint.");
            else if (cache.Count == 1)
            {
                endpoint = cache.Paths[0];
                inputs = await cache.GetValueAsync(endpoint);
            }
            else
                throw Fault($"{cache.Count} GraphQL endpoints are registered; set ApiTokens:Endpoint to the one holding the token table.");

            if (!inputs.TryGetValue("model", out var m) || m is not IDbModel model
                || !inputs.TryGetValue("connFactory", out var f) || f is not IDbConnFactory connFactory)
                throw Fault($"Endpoint '{endpoint}' has no model or connection.");

            var table = FindTable(model, settings.Table)
                ?? throw Fault($"ApiTokens:Table '{settings.Table}' is not a table of endpoint '{endpoint}'.");
            foreach (var column in RequiredColumns)
            {
                if (!table.ColumnLookup.ContainsKey(column))
                    throw Fault($"ApiTokens:Table '{settings.Table}' has no '{column}' column.");
            }
            if (table.KeyColumns.Count() != 1)
                throw Fault($"ApiTokens:Table '{settings.Table}' needs a single-column primary key.");
            RequireProtected(table, settings.Table);

            IDbTable? people;
            ColumnDto? key = null;
            if (settings.PeopleTable is not null)
                people = FindTable(model, settings.PeopleTable)
                    ?? throw Fault($"ApiTokens:People:Table '{settings.PeopleTable}' is not a table of endpoint '{endpoint}'.");
            else
            {
                var link = table.SingleLinks.Values.FirstOrDefault(l =>
                    ReferenceEquals(l.ChildTable, table)
                    && string.Equals(l.ChildId.ColumnName, "person_id", StringComparison.OrdinalIgnoreCase));
                people = link?.ParentTable
                    ?? throw Fault($"ApiTokens:Table '{settings.Table}'.person_id has no foreign key to a served table; serve the people table, or set ApiTokens:People:Table.");
                key = link.ParentId;
            }
            if (settings.PeopleKey is not null)
                key = people.ColumnLookup.TryGetValue(settings.PeopleKey, out var named) ? named
                    : throw Fault($"ApiTokens:People:Key '{settings.PeopleKey}' is not a column of '{people.DbName}'.");
            key ??= people.KeyColumns.Count() == 1 ? people.KeyColumns.Single()
                : throw Fault($"'{people.DbName}' needs a single-column primary key, or set ApiTokens:People:Key.");
            foreach (var column in new[] { settings.SubjectColumn, settings.EmailColumn })
            {
                if (!people.ColumnLookup.ContainsKey(column))
                    throw Fault($"The people table '{people.DbName}' has no '{column}' column (ApiTokens:People).");
            }
            return new ApiTokenStore(model, connFactory, table, people, key, settings) { Endpoint = endpoint };
        }

        /// <summary>The row whose digest is <paramref name="hash"/>, or null.</summary>
        public Task<ApiTokenRow?> FindAsync(byte[] hash, CancellationToken cancellationToken)
            => ReadAsync(connection => FindAsync(connection, hash, cancellationToken), cancellationToken);

        private async Task<ApiTokenRow?> FindAsync(DbConnection connection, byte[] hash, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = _lookupSql;
            Add(command, "hash", _hashIsText ? Convert.ToHexStringLower(hash) : hash);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return null;
            var row = new ApiTokenRow(
                reader.GetValue(0),
                reader.GetValue(1),
                Core.Auth.ReadOnlyCaller.IsTrue(Value(reader, 2)),
                Timestamp(Value(reader, 3)),
                Timestamp(Value(reader, 4)),
                Timestamp(Value(reader, 5)),
                StoredHash(Value(reader, 6)),
                Value(reader, 7)?.ToString(),
                Value(reader, 8)?.ToString());
            // The digest is unique; a second row is a broken constraint, never a match.
            return await reader.ReadAsync(cancellationToken) ? null : row;
        }

        /// <summary>
        /// Whether token <paramref name="id"/> still exists, unrevoked and unexpired at
        /// <paramref name="now"/>. A long-lived connection (the binary WebSocket, a chat stream)
        /// asks before each message, so revoking ends it on the next one.
        /// </summary>
        public async Task<bool> IsLiveAsync(string id, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var key = Table.KeyColumns.Single();
            object typed = id;
            if (key.DataType.Contains("uuid", StringComparison.OrdinalIgnoreCase) || key.DataType.Contains("uniqueidentifier", StringComparison.OrdinalIgnoreCase))
            {
                if (!Guid.TryParse(id, out var guid))
                    return false;
                typed = guid;
            }
            else if (!key.DataType.Contains("char", StringComparison.OrdinalIgnoreCase) && !key.DataType.Contains("text", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    return false;
                typed = number;
            }
            return await ReadAsync(connection => IsLiveAsync(connection, typed, now, cancellationToken), cancellationToken);
        }

        private async Task<bool> IsLiveAsync(DbConnection connection, object id, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = _liveSql;
            Add(command, "id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return false;
            var revoked = Timestamp(Value(reader, 0));
            var expires = Timestamp(Value(reader, 1));
            return revoked is null && (expires is null || expires > now);
        }

        // Every request that carries a token reads, so the read itself proves the connection: one round trip.
        private async Task<T> ReadAsync<T>(Func<DbConnection, Task<T>> read, CancellationToken cancellationToken)
        {
            var (connection, value) = await WriteConnection.OpenAsync(_connFactory, read, cancellationToken);
            await connection.DisposeAsync();
            return value;
        }

        /// <summary>Stamps <c>last_used_at</c> when the row's stamp is older than <see cref="LastUsedResolution"/>.</summary>
        public async Task TouchAsync(ApiTokenRow row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (row.LastUsedAt is { } last && now - last < LastUsedResolution)
                return;
            await using var connection = await WriteConnection.OpenAsync(_connFactory, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = _touchSql;
            Add(command, "now", now.UtcDateTime);
            Add(command, "cutoff", (now - LastUsedResolution).UtcDateTime);
            Add(command, "id", row.Id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>The value written to <c>token_hash</c> for <paramref name="hash"/>: the bytes, or hex for a text column.</summary>
        public object HashValue(byte[] hash) => _hashIsText ? Convert.ToHexStringLower(hash) : hash;

        private void Add(DbCommand command, string name, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = _p + name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        private static object? Value(DbDataReader reader, int ordinal)
            => reader.IsDBNull(ordinal) ? null : reader.GetValue(ordinal);

        private static bool IsText(ColumnDto column)
            => column.DataType.Contains("char", StringComparison.OrdinalIgnoreCase)
               || column.DataType.Contains("text", StringComparison.OrdinalIgnoreCase);

        private static byte[] StoredHash(object? value) => value switch
        {
            byte[] bytes => bytes,
            string hex when hex.Length == 64 => TryHex(hex),
            _ => Array.Empty<byte>(),
        };

        private static byte[] TryHex(string hex)
        {
            try { return Convert.FromHexString(hex); }
            catch (FormatException) { return Array.Empty<byte>(); }
        }

        internal static DateTimeOffset? Timestamp(object? value) => value switch
        {
            null => null,
            DateTimeOffset offset => offset,
            DateTime { Kind: DateTimeKind.Local } local => new DateTimeOffset(local.ToUniversalTime()),
            // timestamptz reads as UTC; a zone-less timestamp is taken as UTC.
            DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
            string text => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed
                // An unreadable timestamp must not read as "never": an expiry or revocation the
                // server cannot read refuses the token.
                : DateTimeOffset.MinValue,
            _ => DateTimeOffset.MinValue,
        };

        /// <summary>The columns a caller must never write: who the token is, what it may do, how long it lives.</summary>
        internal static readonly string[] WriteDeniedColumns = { "person_id", "token_prefix", "read_only", "expires_at" };

        /// <summary>
        /// Refuses to serve tokens from a table whose metadata would let a caller forge or widen one:
        /// <c>token_hash</c> must be <c>visibility: hidden</c>, the table must declare a policy that
        /// gives callers no <c>create</c> (tokens are minted only by the endpoint), and
        /// <c>person_id</c>, <c>token_prefix</c>, <c>read_only</c> and <c>expires_at</c> must be
        /// <c>policy-write-deny</c>: a caller who could rewrite <c>person_id</c> would become anyone,
        /// and one who could clear <c>read_only</c> or <c>expires_at</c> would widen a token.
        /// </summary>
        internal static void RequireProtected(IDbTable table, string name)
        {
            if (!table.ColumnLookup["token_hash"].CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                throw Fault($"ApiTokens:Table '{name}'.token_hash must be visibility: hidden.");
            var policy = Core.Auth.PolicyConfigCollector.FromTable(table);
            if (!policy.HasPolicy || policy.AllowedActions.ContainsKey(Core.Auth.PolicyAction.Create))
                throw Fault($"ApiTokens:Table '{name}' must declare policy-actions without create: tokens are minted only by the endpoint.");
            foreach (var column in WriteDeniedColumns)
            {
                if (!policy.WriteDenyColumns.Contains(column))
                    throw Fault($"ApiTokens:Table '{name}' must list {column} in policy-write-deny.");
            }
        }

        private static IDbTable? FindTable(IDbModel model, string name)
        {
            var dot = name.IndexOf('.');
            if (dot > 0)
                return model.TryGetTableFromDbName(name[..dot], name[(dot + 1)..], out var qualified) ? qualified : null;
            return model.TryGetTableFromDbName(name, out var bare) ? bare : null;
        }

        private static BifrostExecutionError Fault(string detail)
            => BifrostErrorSink.ServerFault(ApiTokenAuthenticationHandler.WireMessage, detail, nameof(ApiTokenStore));
    }
}
