using System.Data.Common;
using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using Col = BifrostQL.Core.Model.MetadataKeys.FileStorage.UploadColumn;

namespace BifrostQL.Core.Storage.DirectTransfer
{
    /// <summary>Who asked for an upload: the tenant (empty when there is none) and the user id.</summary>
    internal readonly record struct UploadOwner(string Tenant, string Caller);

    /// <summary>One row of the upload store.</summary>
    internal sealed record UploadRecord(
        string TokenHash, UploadOwner Owner, string Table, string Column, string FileKey, long Size,
        string ContentType, string? OriginalName, bool Used);

    /// <summary>
    /// The SQL against the upload store (<see cref="MetadataKeys.FileStorage.UploadStore"/>). Times are
    /// compared by the database, against the clock the caller hands in.
    /// </summary>
    internal sealed class UploadStore
    {
        private readonly IDbTable _table;
        private readonly IDbConnFactory _connFactory;

        private UploadStore(IDbTable table, IDbConnFactory connFactory)
        {
            _table = table;
            _connFactory = connFactory;
        }

        /// <summary>The model's store, or null when it configures none.</summary>
        public static UploadStore? Of(IDbModel model, IDbConnFactory connFactory)
            => UploadStoreConfig.FindStore(model) is { } table ? new UploadStore(table, connFactory) : null;

        private ISqlDialect Dialect => _connFactory.Dialect;
        private string TableRef => Dialect.TableReference(_table.TableSchema, _table.DbName);

        // The contract names a column without regard to case; a case-sensitive database wants its own spelling.
        private string NameOf(string column) => _table.ColumnLookup[column].DbName;
        private string Quoted(string column) => Dialect.EscapeIdentifier(NameOf(column));

        private Dictionary<string, object?> Row(params (string Column, object? Value)[] values)
            => values.ToDictionary(v => NameOf(v.Column), v => v.Value, StringComparer.OrdinalIgnoreCase);

        public Task InsertAsync(UploadRecord record, DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            var row = Row(
                (Col.TokenHash, record.TokenHash),
                (Col.Tenant, record.Owner.Tenant),
                (Col.Caller, record.Owner.Caller),
                (Col.Table, record.Table),
                (Col.Column, record.Column),
                (Col.FileKey, record.FileKey),
                (Col.Size, record.Size),
                (Col.ContentType, record.ContentType),
                (Col.OriginalName, record.OriginalName),
                (Col.CreatedAt, now.UtcDateTime),
                (Col.ExpiresAt, expiresAt.UtcDateTime));
            return ExecuteAsync(MutationCommandExecutor.BuildInsertInto(Dialect, _table, TableRef, row.Keys) + ";", row, cancellationToken);
        }

        /// <summary>
        /// The unused, unexpired record under <paramref name="tokenHash"/>, or null: a token that
        /// never existed, was used, or has expired reads the same.
        /// </summary>
        public async Task<UploadRecord?> FindOpenAsync(string tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var rows = await ReadAsync(
                new Predicate(this).Where(Col.TokenHash, "=", tokenHash).Unused().Where(Col.ExpiresAt, ">", now.UtcDateTime),
                limit: 1, cancellationToken);
            return rows.Count == 1 ? rows[0] : null;
        }

        /// <summary>
        /// How many uploads of <paramref name="owner"/> may still hold a file no row names: all but
        /// those a write used, until the sweep has removed the file and then the record.
        /// </summary>
        public async Task<long> CountHeldAsync(UploadOwner owner, CancellationToken cancellationToken)
        {
            var held = new Predicate(this).Where(Col.Tenant, "=", owner.Tenant).Where(Col.Caller, "=", owner.Caller).UnusedOrRetired();
            await using var connection = _connFactory.GetConnection();
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {TableRef} WHERE {held.Sql}";
            DbParameterBinder.AddExtraParameters(command, held.Parameters);
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Marks the token used, on the write's own transaction, and records the object the write's
        /// row names. True for exactly one transaction that commits: the second one's update waits on
        /// the first's row lock, then finds <c>used_at</c> set and changes nothing. Read back rather than
        /// counted: SQL Server reports no count under <c>NOCOUNT</c> and a trigger's own on top of the
        /// update's, while only this write knows <paramref name="finalKey"/>.
        /// </summary>
        public async Task<bool> ClaimAsync(
            DbConnection connection, DbTransaction transaction, string tokenHash, string finalKey, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var data = Row((Col.TokenHash, tokenHash), (Col.UsedAt, now.UtcDateTime), (Col.FileKey, finalKey));
            await MutationCommandExecutor.ExecuteNonQuery(
                connection, transaction, ClaimSql(Col.UsedAt, Col.FileKey), data, cancellationToken: cancellationToken);
            return await FindAsync(connection, transaction, tokenHash, cancellationToken) is { } claimed && claimed.FileKey == finalKey;
        }

        /// <summary>
        /// Marks an unused token used so no write can: the sweep's claim. The row keeps its staging key,
        /// which is how a sweep that finds it later (this one died) knows no row names its file. False when
        /// a write used the token first. True for two sweeps at once, which then remove the same files.
        /// </summary>
        public async Task<bool> RetireAsync(string tokenHash, string stagingKey, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await using var connection = _connFactory.GetConnection();
            await connection.OpenAsync(cancellationToken);
            await MutationCommandExecutor.ExecuteNonQuery(
                connection, null, ClaimSql(Col.UsedAt), Row((Col.TokenHash, tokenHash), (Col.UsedAt, now.UtcDateTime)),
                cancellationToken: cancellationToken);
            return await FindAsync(connection, null, tokenHash, cancellationToken) is { Used: true } retired && retired.FileKey == stagingKey;
        }

        private async Task<UploadRecord?> FindAsync(
            DbConnection connection, DbTransaction? transaction, string tokenHash, CancellationToken cancellationToken)
        {
            var rows = await ReadAsync(
                connection, transaction, new Predicate(this).Where(Col.TokenHash, "=", tokenHash), limit: 1, cancellationToken);
            return rows.Count == 1 ? rows[0] : null;
        }

        /// <summary>
        /// The records that expired before <paramref name="cutoff"/>, used or not, in token-hash order
        /// after <paramref name="after"/>.
        /// </summary>
        public Task<IReadOnlyList<UploadRecord>> ListExpiredAsync(
            DateTimeOffset cutoff, string? after, int limit, CancellationToken cancellationToken)
        {
            var expired = new Predicate(this).Where(Col.ExpiresAt, "<", cutoff.UtcDateTime);
            return ReadAsync(after is null ? expired : expired.Where(Col.TokenHash, ">", after), limit, cancellationToken);
        }

        /// <summary>Deletes a record that is used (or retired); an unused one is left alone.</summary>
        public Task DeleteUsedAsync(string tokenHash, CancellationToken cancellationToken)
            => ExecuteAsync(
                $"DELETE FROM {TableRef} WHERE {KeyPredicate} AND {Quoted(Col.UsedAt)} IS NOT NULL;",
                Row((Col.TokenHash, tokenHash)), cancellationToken);

        /// <summary>Deletes a record nobody was given the token of.</summary>
        public Task DeleteAsync(string tokenHash, CancellationToken cancellationToken)
            => ExecuteAsync($"DELETE FROM {TableRef} WHERE {KeyPredicate};", Row((Col.TokenHash, tokenHash)), cancellationToken);

        private string KeyPredicate => MutationCommandExecutor.BuildKeyPredicate(Dialect, _table, Row((Col.TokenHash, "")));

        private string ClaimSql(params string[] set) => MutationCommandExecutor.BuildUpdateSql(
            Dialect, _table, TableRef, set.Select(NameOf).ToArray(), Row((Col.TokenHash, "")), $" AND {Quoted(Col.UsedAt)} IS NULL");

        private async Task<int> ExecuteAsync(string sql, Dictionary<string, object?> data, CancellationToken cancellationToken)
        {
            await using var connection = _connFactory.GetConnection();
            await connection.OpenAsync(cancellationToken);
            return await MutationCommandExecutor.ExecuteNonQuery(connection, null, sql, data, cancellationToken: cancellationToken);
        }

        private static readonly string[] ReadColumns =
        [
            Col.TokenHash, Col.Tenant, Col.Caller, Col.Table, Col.Column, Col.FileKey, Col.Size, Col.ContentType,
            Col.OriginalName, Col.UsedAt,
        ];

        private async Task<IReadOnlyList<UploadRecord>> ReadAsync(Predicate which, int limit, CancellationToken cancellationToken)
        {
            await using var connection = _connFactory.GetConnection();
            await connection.OpenAsync(cancellationToken);
            return await ReadAsync(connection, null, which, limit, cancellationToken);
        }

        private async Task<IReadOnlyList<UploadRecord>> ReadAsync(
            DbConnection connection, DbTransaction? transaction, Predicate which, int limit, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                $"SELECT {string.Join(", ", ReadColumns.Select(Quoted))} FROM {TableRef} WHERE {which.Sql} " +
                Dialect.Pagination([$"{Quoted(Col.TokenHash)} ASC"], null, limit);
            DbParameterBinder.AddExtraParameters(command, which.Parameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var records = new List<UploadRecord>();
            while (await reader.ReadAsync(cancellationToken))
                records.Add(new UploadRecord(
                    // Trimmed: a fixed-width character column pads what it holds.
                    reader.GetString(0).TrimEnd(), new UploadOwner(reader.GetString(1), reader.GetString(2)),
                    reader.GetString(3), reader.GetString(4), reader.GetString(5),
                    Convert.ToInt64(reader.GetValue(6), CultureInfo.InvariantCulture), reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8), !reader.IsDBNull(9)));
            return records;
        }

        /// <summary>A predicate over the store's columns, with the parameters it names.</summary>
        private sealed class Predicate(UploadStore store)
        {
            private readonly SqlParameterCollection _parameters = new();
            private readonly List<string> _terms = new();

            public string Sql => string.Join(" AND ", _terms);
            public IReadOnlyList<SqlParameterInfo> Parameters => _parameters.Parameters;

            public Predicate Where(string column, string op, object value)
            {
                _terms.Add(Compared(column, op, value));
                return this;
            }

            public Predicate Unused()
            {
                _terms.Add(IsUnused);
                return this;
            }

            // A write's claim gives the record the key of its copy; a sweep's leaves the staging key.
            public Predicate UnusedOrRetired()
            {
                _terms.Add($"({IsUnused} OR {Compared(Col.FileKey, "LIKE", DirectUploads.StagingPrefix + "%")})");
                return this;
            }

            private string IsUnused => $"{store.Quoted(Col.UsedAt)} IS NULL";

            private string Compared(string column, string op, object value)
            {
                var (dialect, type) = (store.Dialect, store._table.ColumnLookup[column].ParameterDataType);
                var parameter = _parameters.AddParameter(value);
                return DbParameterBinder.ComparisonColumn(dialect, store.Quoted(column), type, value) +
                    $" {op} " + DbParameterBinder.ComparisonPlaceholder(dialect, parameter.Name, type, value);
            }
        }
    }
}
