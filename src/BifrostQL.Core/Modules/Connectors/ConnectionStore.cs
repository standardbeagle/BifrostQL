using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Modules.Connectors
{
    /// <summary>A connection row's provider and credentials, decrypted. A class, so no generated <c>ToString</c> prints a secret.</summary>
    public sealed class ConnectionCredentials
    {
        /// <summary>The row's <c>provider</c>: a <c>Connectors:Providers</c> key.</summary>
        public string? Provider { get; init; }

        /// <summary>The OAuth access token. Never logged.</summary>
        public string? AccessToken { get; init; }

        /// <summary>The OAuth refresh token. Never logged.</summary>
        public string? RefreshToken { get; init; }

        /// <summary>
        /// The <c>refresh_token</c> column's value as stored (ciphertext when encrypted): what
        /// <see cref="ConnectionStore.WriteTokensAsync"/> compares to tell whether the row still holds
        /// the refresh token a refresh started from. Never logged.
        /// </summary>
        internal object? StoredRefreshToken { get; init; }

        /// <summary>When <see cref="AccessToken"/> expires, when known.</summary>
        public DateTimeOffset? TokenExpiresAt { get; init; }

        /// <summary>The provider's id for the connected account (a header value for platform and tenant headers).</summary>
        public string? ExternalAccountId { get; init; }

        /// <summary>A pasted API key (or client id). Never logged.</summary>
        public string? ApiKey { get; init; }

        /// <summary>A pasted API secret (or client secret). Never logged.</summary>
        public string? ApiSecret { get; init; }

        /// <summary>Nothing about the values.</summary>
        public override string ToString() => nameof(ConnectionCredentials);
    }

    /// <summary>
    /// Reads and writes the credential columns of a <c>Connectors:ConnectionsTable</c> row, as the
    /// system and outside the GraphQL write path (these columns are hidden from every caller).
    /// A column marked <c>encrypt</c> is decrypted on read and encrypted on write with its
    /// <c>key-ref</c>, exactly as the field-encryption transformers do; without an
    /// <see cref="EnvelopeKeyManager"/> such a column cannot be read and the read fails.
    /// <para>Columns: <c>id</c> (key), <c>provider</c>, <c>access_token</c>, <c>refresh_token</c>,
    /// <c>token_expires_at</c>, <c>external_account_id</c>, <c>api_key</c>, <c>api_secret</c>. A column the
    /// table does not have reads as null and is never written.</para>
    /// </summary>
    public sealed class ConnectionStore
    {
        /// <summary>The credential columns, by name.</summary>
        public static readonly IReadOnlyList<string> Columns = new[]
        {
            "provider", "access_token", "refresh_token", "token_expires_at", "external_account_id", "api_key", "api_secret",
        };

        // The columns WriteTokensAsync writes.
        private static readonly string[] TokenColumns = { "access_token", "refresh_token", "token_expires_at" };

        private readonly IDbTable _table;
        private readonly IDbConnFactory _factory;
        private readonly EnvelopeKeyManager? _keys;

        private ConnectionStore(IDbTable table, IDbConnFactory factory, EnvelopeKeyManager? keys)
        {
            _table = table;
            _factory = factory;
            _keys = keys;
        }

        /// <summary>
        /// The store for <paramref name="qualifiedTable"/> in <paramref name="model"/>. Throws
        /// <see cref="InvalidOperationException"/> when the table is not in the model, has no
        /// <c>id</c> column, or gives a token column a <c>blind-index</c>: <see cref="WriteTokensAsync"/>
        /// writes those columns itself and keeps no index.
        /// </summary>
        public static ConnectionStore For(IDbModel model, IDbConnFactory factory, string qualifiedTable, EnvelopeKeyManager? keys)
        {
            var table = ModelTableReference.Find(model, qualifiedTable)
                ?? throw new InvalidOperationException($"Connectors:ConnectionsTable '{qualifiedTable}' is not a table of the model.");
            if (Column(table, "id") is null)
                throw new InvalidOperationException($"Connectors:ConnectionsTable '{qualifiedTable}' has no 'id' column.");
            foreach (var name in TokenColumns)
                if (!string.IsNullOrWhiteSpace(Column(table, name)?.GetMetadataValue(MetadataKeys.Crypto.BlindIndex)))
                    throw new InvalidOperationException(
                        $"Connectors:ConnectionsTable '{qualifiedTable}' sets '{MetadataKeys.Crypto.BlindIndex}' on '{name}'; " +
                        "a token refresh does not maintain a blind index. Remove it from that column.");
            return new ConnectionStore(table, factory, keys);
        }

        /// <summary>The row with id <paramref name="id"/>, or null when there is none.</summary>
        public async Task<ConnectionCredentials?> ReadAsync(string id, CancellationToken ct)
        {
            var dialect = _factory.Dialect;
            var present = Columns.Select(name => Column(_table, name)).Where(c => c is not null).Select(c => c!).ToList();
            if (present.Count == 0)
                return new ConnectionCredentials();
            var idColumn = Column(_table, "id")!;
            var sql = $"SELECT {string.Join(", ", present.Select(c => dialect.EscapeIdentifier(c.DbName)))} " +
                      $"FROM {dialect.TableReference(_table.TableSchema, _table.DbName)} " +
                      $"WHERE {dialect.EscapeIdentifier(idColumn.DbName)} = {dialect.CastParameterReference(dialect.ParameterPrefix + "id", idColumn.DataType)}";

            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            await using (var connection = await WriteConnection.OpenAsync(_factory, ct))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                Add(command, dialect.ParameterPrefix + "id", id);
                await using var reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                    return null;
                for (var i = 0; i < present.Count; i++)
                    values[present[i].ColumnName] = await reader.IsDBNullAsync(i, ct) ? null : reader.GetValue(i);
            }

            var text = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in present)
                text[column.ColumnName] = values[column.ColumnName] is { } raw ? await DecryptAsync(column, raw, ct) : null;
            string? Text(string name) => Column(_table, name) is { } c && text.TryGetValue(c.ColumnName, out var v) ? v : null;
            object? expiry = Column(_table, "token_expires_at") is { } e && values.TryGetValue(e.ColumnName, out var rawExpiry)
                ? (IsEncrypted(e) ? text[e.ColumnName] : rawExpiry)
                : null;

            return new ConnectionCredentials
            {
                Provider = Text("provider"),
                AccessToken = Text("access_token"),
                RefreshToken = Text("refresh_token"),
                StoredRefreshToken = Column(_table, "refresh_token") is { } r && values.TryGetValue(r.ColumnName, out var rawRefresh) ? rawRefresh : null,
                TokenExpiresAt = ParseInstant(expiry),
                ExternalAccountId = Text("external_account_id"),
                ApiKey = Text("api_key"),
                ApiSecret = Text("api_secret"),
            };
        }

        /// <summary>
        /// Writes refreshed OAuth tokens to row <paramref name="id"/>: the access token, the refresh
        /// token when the provider rotated it (null keeps the stored one), and the expiry. Each
        /// encrypted column is written as ciphertext.
        /// <para>The write is made only while the row still holds the refresh token the refresh
        /// started from (<paramref name="refreshedFrom"/>'s <see cref="ConnectionCredentials.StoredRefreshToken"/>).
        /// A disconnect clears it and a reconnect or another refresh replaces it; then nothing is
        /// written and this returns false, so a refresh that raced them never puts a token on a
        /// row the person disconnected or connected again.</para>
        /// </summary>
        public async Task<bool> WriteTokensAsync(string id, ConnectionCredentials refreshedFrom, string accessToken, string? refreshToken,
            DateTimeOffset? expiresAt, CancellationToken ct)
        {
            var refreshColumn = Column(_table, "refresh_token");
            if (refreshColumn is null || refreshedFrom.StoredRefreshToken is null)
                return false;
            var dialect = _factory.Dialect;
            var sets = new List<string>();
            var parameters = new List<(string Name, object? Value)>();
            async Task SetAsync(string name, object? value)
            {
                var column = Column(_table, name);
                if (column is null)
                    return;
                var parameter = "p_" + name;
                object? stored = value;
                if (value is not null && IsEncrypted(column))
                {
                    stored = await EncryptAsync(column, value is DateTimeOffset at
                        ? at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                        : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", ct);
                    sets.Add($"{dialect.EscapeIdentifier(column.DbName)} = {dialect.ParameterPrefix}{parameter}");
                }
                else if (value is DateTimeOffset instant)
                {
                    stored = IsTimeType(column.DataType)
                        ? instant.UtcDateTime
                        : instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                    sets.Add($"{dialect.EscapeIdentifier(column.DbName)} = {dialect.CastParameterReference(dialect.ParameterPrefix + parameter, column.DataType)}");
                }
                else
                {
                    sets.Add($"{dialect.EscapeIdentifier(column.DbName)} = {dialect.CastParameterReference(dialect.ParameterPrefix + parameter, column.DataType)}");
                }
                parameters.Add((dialect.ParameterPrefix + parameter, stored));
            }

            await SetAsync("access_token", accessToken);
            if (refreshToken is not null)
                await SetAsync("refresh_token", refreshToken);
            await SetAsync("token_expires_at", expiresAt);
            if (sets.Count == 0)
                return false;

            var idColumn = Column(_table, "id")!;
            var sql = $"UPDATE {dialect.TableReference(_table.TableSchema, _table.DbName)} SET {string.Join(", ", sets)} " +
                      $"WHERE {dialect.EscapeIdentifier(idColumn.DbName)} = {dialect.CastParameterReference(dialect.ParameterPrefix + "id", idColumn.DataType)} " +
                      $"AND {dialect.EscapeIdentifier(refreshColumn.DbName)} = {dialect.CastParameterReference(dialect.ParameterPrefix + "p_refreshed_from", refreshColumn.DataType)}";
            await using var connection = await WriteConnection.OpenAsync(_factory, ct);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
                Add(command, name, value);
            Add(command, dialect.ParameterPrefix + "id", id);
            Add(command, dialect.ParameterPrefix + "p_refreshed_from", refreshedFrom.StoredRefreshToken);
            return await command.ExecuteCountedWriteAsync(dialect, ct) == 1;
        }

        private static ColumnDto? Column(IDbTable table, string name)
            => table.Columns.FirstOrDefault(c => string.Equals(c.ColumnName, name, StringComparison.OrdinalIgnoreCase));

        private static bool IsEncrypted(ColumnDto column)
            => !string.IsNullOrWhiteSpace(column.GetMetadataValue(MetadataKeys.Crypto.Encrypt));

        private static bool IsTimeType(string? dataType)
            => dataType is not null && (dataType.Contains("time", StringComparison.OrdinalIgnoreCase)
                                        || dataType.Contains("date", StringComparison.OrdinalIgnoreCase));

        private async Task<string> DecryptAsync(ColumnDto column, object raw, CancellationToken ct)
        {
            var text = raw as string ?? Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "";
            if (!IsEncrypted(column))
                return text;
            var keyRef = column.GetMetadataValue(MetadataKeys.Crypto.KeyRef);
            if (_keys is null || string.IsNullOrWhiteSpace(keyRef))
                throw new InvalidOperationException(
                    $"Connection column '{_table.DbName}.{column.ColumnName}' is encrypted but no encryption key manager is configured.");
            var version = FieldCipher.PeekKeyVersion(text);
            var dek = version is int v
                ? await _keys.GetDataKeyAsync(keyRef, v, ct)
                : await _keys.GetDataKeyAsync(keyRef, ct);
            return FieldCipher.Decrypt(dek, text, CryptoAad.Build(_table.TableSchema, _table.DbName, column.ColumnName));
        }

        private async Task<string> EncryptAsync(ColumnDto column, string plaintext, CancellationToken ct)
        {
            var keyRef = column.GetMetadataValue(MetadataKeys.Crypto.KeyRef);
            if (_keys is null || string.IsNullOrWhiteSpace(keyRef))
                throw new InvalidOperationException(
                    $"Connection column '{_table.DbName}.{column.ColumnName}' is encrypted but no encryption key manager is configured.");
            var version = await _keys.GetCurrentVersionAsync(keyRef, ct);
            var dek = await _keys.GetDataKeyAsync(keyRef, version, ct);
            return FieldCipher.Encrypt(dek, plaintext, CryptoAad.Build(_table.TableSchema, _table.DbName, column.ColumnName), version);
        }

        private static DateTimeOffset? ParseInstant(object? value) => value switch
        {
            null => null,
            DateTimeOffset at => at,
            DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()),
            string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,
            _ => null,
        };

        private static void Add(DbCommand command, string name, object? value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            if (value is string or null)
                parameter.DbType = DbType.String;
            command.Parameters.Add(parameter);
        }
    }
}
