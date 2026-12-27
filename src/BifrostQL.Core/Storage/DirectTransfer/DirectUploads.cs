using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Storage.DirectTransfer
{
    /// <summary>
    /// Upload tokens: made by <c>_fileUploadTarget</c> and used once by a write.
    ///
    /// <para><b>Two keys.</b> The client's bytes land under a staging key it holds an address for
    /// until the token expires. A write never lets a row name that key: it copies the object it
    /// measured to a key of its own, which no client ever holds an address for, so what a row names
    /// cannot change after the write checked it.</para>
    ///
    /// <para><b>What a crash leaves.</b> No transaction covers the database and the store, so the
    /// order makes every gap harmless: the copy exists before the row's transaction starts, and the
    /// token is claimed (with the copy's key) inside that transaction. A crash before the commit
    /// leaves an unused token and a copy no row names; one after it leaves the staged object. Neither
    /// is a row without its file, and <see cref="UploadSweep"/> removes both, found through the
    /// token's row: every copy sits in a folder named after the staged object.</para>
    ///
    /// <para><b>Expiry</b> is judged when a write begins: one that began in time may finish. Its copy is
    /// given <see cref="FileStorageService.InsertUploadTimeout"/>, and the sweep, which starts well
    /// after that, ends the token for good.</para>
    /// </summary>
    internal sealed class DirectUploads
    {
        /// <summary>How long a token lives; a bucket's <c>maxurlexpiry</c> can only shorten it.</summary>
        public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The most uploads one caller may hold that no write used, expired ones included until the sweep
        /// has removed their files, however often that fails. A form's files and a few retries fit; a caller that only ever asks is
        /// stopped before it fills the store.
        /// </summary>
        public const int MaxOpenPerCaller = 100;

        internal const string StagingPrefix = FileMetadata.StagingSegment + "/";

        private readonly FileStorageService _storage;
        private readonly TimeProvider _time;

        public DirectUploads(FileStorageService storage, TimeProvider? time = null)
        {
            _storage = storage;
            _time = time ?? TimeProvider.System;
        }

        /// <summary>The uploads of one request, on the host's clock when it registers one.</summary>
        public static DirectUploads For(FileStorageService storage, IServiceProvider? services)
            => new(storage, services?.GetService(typeof(TimeProvider)) as TimeProvider);

        /// <summary>An upload a client may now make: a <c>PUT</c> of the file with exactly these headers.</summary>
        internal sealed record Target(string Url, string Token, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

        /// <summary>
        /// Records a token for one file and answers where its bytes go. The caller has passed the
        /// column's write policy; the limits are checked here, before anything is signed or stored.
        /// </summary>
        public async Task<Target> IssueAsync(
            IDbModel model, IDbConnFactory connFactory, IDictionary<string, object?> userContext, IDirectTransferRoutes? routes,
            IDbTable table, ColumnDto column, string? fileName, string contentType, long size, CancellationToken cancellationToken)
        {
            var owner = OwnerOf(model, userContext) ?? throw FileStorageErrors.UploadAnonymous();
            var bucket = _storage.CheckLimits(table, column, model, size, contentType);
            var store = StoreOf(model, connFactory);
            var now = _time.GetUtcNow();
            var expiresAt = now + Min(Lifetime, TimeSpan.FromMinutes(bucket.MaxPresignedUrlExpirationMinutes));

            var token = UploadToken.New();
            var fileKey = StagingPrefix + FinalKeyBase(table, column) + UploadToken.NewObjectName();
            var upload = ProviderOf(bucket) switch
            {
                IPresignedTransferProvider presigned => await presigned.CreateUploadUrlAsync(
                    bucket, fileKey, contentType, size, expiresAt, cancellationToken),
                IHostedTransferProvider when routes is not null => new PresignedUpload(
                    routes.UploadAddress(UploadToken.RouteSecretOf(token)),
                    new Dictionary<string, string> { ["Content-Type"] = contentType }),
                IHostedTransferProvider => throw FileStorageErrors.DirectTransferUnavailable(
                    "This server has no address to send the file to."),
                _ => throw Unsupported(),
            };
            var hash = UploadToken.HashOf(token);
            try
            {
                await store.InsertAsync(
                    new UploadRecord(hash, owner, NameOf(table), column.DbName, fileKey, size, contentType, fileName, Used: false),
                    now, expiresAt, cancellationToken);
                // Counted after the insert: of any number of requests on any number of hosts, the last one
                // recorded counts all the others, so no more than the limit are ever answered. Requests that
                // meet at the limit may all be refused.
                if (await store.CountHeldAsync(owner, cancellationToken) > MaxOpenPerCaller)
                    throw FileStorageErrors.UploadLimit(MaxOpenPerCaller);
            }
            catch
            {
                await GiveBackAsync(store, hash, table, column);
                throw;
            }
            return new Target(upload.Url, token, upload.Headers, expiresAt);
        }

        /// <summary>
        /// Removes the record of a target nobody is told of, so it does not count against its caller.
        /// Not with the request's token: a caller that hung up is one way here.
        /// </summary>
        private static async Task GiveBackAsync(UploadStore store, string hash, IDbTable table, ColumnDto column)
        {
            try
            {
                await store.DeleteAsync(hash, CancellationToken.None);
            }
            catch (Exception ex)
            {
                BifrostErrorSink.Handled(nameof(DirectUploads),
                    $"Could not remove the record of an upload of {Describe(table, column)} that was not issued; the upload sweep removes it", ex);
            }
        }

        /// <summary>
        /// The upload <paramref name="token"/> names, checked for this caller, table and column and
        /// measured in the store. Refused alike for every reason a token does not fit; the limits
        /// are checked again, since the column's may have changed since the token was made.
        /// </summary>
        public async Task<StagedUpload> ResolveAsync(
            IDbModel model, IDbConnFactory connFactory, IDictionary<string, object?> userContext,
            IDbTable table, ColumnDto column, string token, CancellationToken cancellationToken)
        {
            if (!UploadToken.IsWellFormed(token) || !UploadStoreConfig.IsDirect(column)
                || OwnerOf(model, userContext) is not { } owner)
                throw FileStorageErrors.UploadTokenInvalid();
            var store = StoreOf(model, connFactory);
            var record = await store.FindOpenAsync(UploadToken.HashOf(token), _time.GetUtcNow(), cancellationToken);
            if (record is null
                || record.Owner != owner
                || !string.Equals(record.Table, NameOf(table), StringComparison.Ordinal)
                || !string.Equals(record.Column, column.DbName, StringComparison.Ordinal)
                || Locate(table, column, record.FileKey) is not { IsStaged: true } located)
                throw FileStorageErrors.UploadTokenInvalid();

            var bucket = _storage.CheckLimits(table, column, model, record.Size, record.ContentType);
            var provider = ProviderOf(bucket) as IDirectTransferProvider ?? throw Unsupported();
            StoredObject? stored;
            try
            {
                stored = await provider.StatAsync(bucket, record.FileKey, cancellationToken);
            }
            catch (Exception ex) when (ex is not BifrostExecutionError and not OperationCanceledException)
            {
                throw FileStorageErrors.StorageFailed($"Measuring the upload of a {Describe(table, column)} at '{record.FileKey}' failed", ex);
            }
            if (stored is null || stored.Size != record.Size)
                throw FileStorageErrors.UploadIncomplete();

            var pointer = _storage.NewTransferPointer(
                table, column, model, $"{located.Folder}/{UploadToken.NewObjectName()}", stored, record.OriginalName, record.ContentType);
            return new StagedUpload(
                store, provider, bucket, record, stored, pointer, Describe(table, column), _time, _storage.InsertUploadTimeout);
        }

        /// <summary>Where the objects of one upload are: the staged one, and the folder of the copies writes made of it.</summary>
        internal sealed record Location(string StagingKey, string Folder, bool IsStaged);

        /// <summary>
        /// The objects of the upload whose record for this column holds <paramref name="fileKey"/>: the
        /// staging key while no write used the token, a copy's after. Null for a key this class did not
        /// make for the column, so nothing is ever deleted by a key that is only near one. The two forms
        /// cannot be confused: <see cref="FileMetadata.TableSegment"/> never yields the staging folder.
        /// </summary>
        internal static Location? Locate(IDbTable table, ColumnDto column, string fileKey)
        {
            var folder = FinalKeyBase(table, column);
            var isStaged = fileKey.StartsWith(StagingPrefix + folder, StringComparison.Ordinal);
            if (!isStaged && !fileKey.StartsWith(folder, StringComparison.Ordinal))
                return null;
            var names = fileKey[(folder.Length + (isStaged ? StagingPrefix.Length : 0))..].Split('/');
            return names.Length == (isStaged ? 1 : 2) && names.All(UploadToken.IsObjectName)
                ? new Location(StagingPrefix + folder + names[0], folder + names[0], isStaged)
                : null;
        }

        /// <summary>
        /// The caller a transfer belongs to: the tenant the read and write paths scope by and the user
        /// id. Null without a user id: two such callers could use each other's uploads. Refused when
        /// either claim is not a single value.
        /// </summary>
        internal static UploadOwner? OwnerOf(IDbModel model, IDictionary<string, object?> userContext)
        {
            var tenant = TenantFilterTransformer.ReadTenantValue(model, userContext) ?? string.Empty;
            var caller = OperationIdExecution.CallerOf(userContext);
            return string.IsNullOrWhiteSpace(caller) ? null : new UploadOwner(tenant, caller);
        }

        internal static string NameOf(IDbTable table) => $"{table.TableSchema}.{table.DbName}";

        /// <summary>The column a store row or a signed address names, exposed or hidden; null when the model has none.</summary>
        internal static (IDbTable Table, ColumnDto Column)? FindColumn(IDbModel model, string tableName, string columnName)
        {
            var table = model.Tables.Concat(model.HiddenTables)
                .FirstOrDefault(t => string.Equals(NameOf(t), tableName, StringComparison.Ordinal));
            var column = table?.Columns.FirstOrDefault(c => string.Equals(c.DbName, columnName, StringComparison.Ordinal));
            return column is null ? null : (table!, column);
        }

        private static string Describe(IDbTable table, ColumnDto column) => $"{NameOf(table)}.{column.ColumnName}";

        private static string FinalKeyBase(IDbTable table, ColumnDto column)
            => $"{FileMetadata.TableSegment(table.DbName)}/{FileMetadata.SanitizeForPath(column.ColumnName)}/";

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        private IStorageProvider ProviderOf(StorageBucketConfig bucket) => _storage.ProviderFor(bucket);

        // ModelConfigValidator refuses a direct column without a store, so a miss is a model that skipped it.
        private static UploadStore StoreOf(IDbModel model, IDbConnFactory connFactory)
            => UploadStore.Of(model, connFactory)
               ?? throw FileStorageErrors.DirectTransferUnavailable("This server keeps no record of uploads, so none can be made.");

        private static BifrostExecutionError Unsupported()
            => FileStorageErrors.DirectTransferUnavailable("This column's storage cannot take a file straight from the client.");
    }

    /// <summary>
    /// One upload on its way into a row: copied to its final key, then claimed on the write's
    /// transaction. Whoever holds it ends with <see cref="DropCopyAsync"/> when the write did not
    /// commit, or <see cref="DropStagedAsync"/> when it did.
    /// </summary>
    internal sealed class StagedUpload
    {
        private readonly UploadStore _store;
        private readonly IDirectTransferProvider _provider;
        private readonly StorageBucketConfig _bucket;
        private readonly UploadRecord _record;
        private readonly StoredObject _stored;
        private readonly string _description;
        private readonly TimeProvider _time;
        private readonly TimeSpan _copyTimeout;
        private bool _copyStarted;

        internal StagedUpload(
            UploadStore store, IDirectTransferProvider provider, StorageBucketConfig bucket, UploadRecord record,
            StoredObject stored, FileMetadata pointer, string description, TimeProvider time, TimeSpan copyTimeout)
        {
            _store = store;
            _provider = provider;
            _bucket = bucket;
            _record = record;
            _stored = stored;
            Pointer = pointer;
            _description = description;
            _time = time;
            _copyTimeout = copyTimeout;
        }

        /// <summary>The value the row is written with: the server's, naming the copy.</summary>
        public FileMetadata Pointer { get; }

        /// <summary>
        /// Copies the measured object to <see cref="Pointer"/>'s key. No transaction is open here. The
        /// store is told only a type a browser may be shown: a plain address of the object answers with
        /// it, and HTML or SVG would run there. The row keeps the type the caller named.
        /// </summary>
        public async Task CopyAsync(CancellationToken cancellationToken)
        {
            _copyStarted = true;
            var copy = await _provider.CopyAsync(
                _bucket, _record.FileKey, _stored, Pointer.FileKey, FilePresentation.StoredType(_record.ContentType), cancellationToken);
            if (copy.Size != _record.Size)
                throw FileStorageErrors.UploadIncomplete();
            Pointer.ETag = copy.ETag;
        }

        /// <summary>
        /// Uses the token on the write's transaction, so the row and the use commit together or not at
        /// all. A token another write used first, or the sweep retired, refuses this one before it writes
        /// anything. The expiry is not judged again: the write began in time (<see cref="DirectUploads"/>).
        /// </summary>
        public async Task ClaimAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            if (!await _store.ClaimAsync(
                    connection, transaction, _record.TokenHash, Pointer.FileKey, _time.GetUtcNow(), cancellationToken))
                throw FileStorageErrors.UploadTokenInvalid();
        }

        /// <summary>Removes this write's own copy; the staged object stays, so the caller may save again.</summary>
        public async Task DropCopyAsync()
        {
            if (_copyStarted)
                await DeleteAsync(Pointer.FileKey, "after its write failed");
        }

        /// <summary>Removes the staged object of a used token.</summary>
        public Task DropStagedAsync() => DeleteAsync(_record.FileKey, "after its write committed");

        /// <summary>Records that the copy was kept because nobody knows whether the row that names it committed.</summary>
        public void KeepCopy(Exception failure)
            => BifrostErrorSink.Handled(nameof(StagedUpload),
                $"The commit of a write to {_description} was interrupted, so its file {Pointer.FileKey} was kept; " +
                "the upload sweep removes it if no row names it", failure);

        /// <summary>
        /// Runs a write that is only this file's: copies the upload, runs <paramref name="write"/>
        /// with it as the write's stored content, and leaves the store as the outcome says. A write
        /// that answers without committing (another request's recorded result) keeps no copy.
        /// </summary>
        public async Task<T> WriteAsync<T>(Func<IStoredContent, Task<T>> write, CancellationToken cancellationToken)
        {
            var content = new SingleWrite(this);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_copyTimeout);
                try
                {
                    await CopyAsync(timeout.Token);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw FileStorageErrors.StorageFailed($"Copying the upload of a {_description} took longer than {_copyTimeout}", ex);
                }
                catch (Exception ex) when (ex is not BifrostExecutionError and not OperationCanceledException)
                {
                    throw FileStorageErrors.StorageFailed($"Copying the upload of a {_description} to '{Pointer.FileKey}' failed", ex);
                }
                var result = await write(content);
                if (!content.IsCommitted)
                    await DropCopyAsync();
                return result;
            }
            catch (Exception ex) when (!content.IsCommitted)
            {
                if (content.IsWritten && !FileInsert.IsRollback(ex))
                    KeepCopy(ex);
                else
                    await DropCopyAsync();
                throw;
            }
            finally
            {
                if (content.IsCommitted)
                    await DropStagedAsync();
            }
        }

        private sealed class SingleWrite(StagedUpload upload) : IStoredContent
        {
            public bool IsWritten { get; private set; }
            public bool IsCommitted { get; private set; }

            public Task ClaimAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
                => upload.ClaimAsync(connection, transaction, cancellationToken);

            public void RowWritten() => IsWritten = true;

            public void Committed() => IsCommitted = true;
        }

        private async Task DeleteAsync(string key, string when)
        {
            try
            {
                // Not the request's token: an aborted request still removes what it made.
                await _provider.DeleteAsync(_bucket, key, CancellationToken.None);
            }
            catch (Exception ex)
            {
                BifrostErrorSink.Handled(nameof(StagedUpload),
                    $"Could not delete the file {key} of {_description} {when}; the upload sweep removes it", ex);
            }
        }
    }
}
