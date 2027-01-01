using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.Transfers;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// One <c>&lt;table&gt;(insertWithFiles: …)</c>: an insert whose file columns arrive as file
    /// contents. It puts a server-made pointer in each file column and stores the bytes, and the
    /// row is then inserted by the ordinary pipeline with nothing left to update.
    ///
    /// <para><b>Order.</b> The policy, every file's size and type, then the whole transformer chain
    /// pass the write before a byte is stored (<see cref="TableMutationPipeline.ThrowIfInsertRefusedAsync"/>).
    /// The bytes are stored with no transaction open, so a slow store holds no connection and no
    /// lock. The insert then runs as any other, every check again, in one transaction: what it
    /// decides is the answer, and its row is visible to no one before the bytes are there.</para>
    ///
    /// <para><b>Cleanup.</b> A write that does not commit removes the objects it stored and no
    /// other: each key holds a fresh GUID and nothing the caller sent
    /// (<see cref="FileStorageService.NewRowPointer"/>), so it can name no earlier object, and
    /// there is no argument through which a caller could send one.</para>
    ///
    /// <para><b>A file sent before the write</b> (<c>uploadToken</c>) goes the same way: its
    /// upload is measured and its pointer made before the chain runs, it is copied to its own key
    /// where the bytes of another file are stored, and its token is used in the row's transaction
    /// (<see cref="StagedUpload"/>).</para>
    /// </summary>
    internal sealed class FileInsert : IStoredContent
    {
        private readonly IDbTable _table;
        private readonly IDbModel _model;
        private readonly FileStorageService _storage;
        private readonly IReadOnlyDictionary<string, object?> _input;
        private readonly List<SentFile> _files = new();
        // Every file whose store was started: a provider that failed half way may have left bytes.
        private readonly List<(ColumnDto Column, FileMetadata Pointer)> _started = new();
        private bool _rowWritten;
        private bool _committed;

        private FileInsert(FileStorageService storage, IDbTable table, IDbModel model, IReadOnlyDictionary<string, object?> input)
        {
            _storage = storage;
            _table = table;
            _model = model;
            _input = input;
        }

        private sealed record SentFile(string Field, ColumnDto Column, byte[]? Content, string? Token, string? Name, string? ContentType)
        {
            public FileMetadata? Pointer { get; set; }

            /// <summary>The upload <see cref="Token"/> names; null for a file sent as content.</summary>
            public StagedUpload? Upload { get; set; }
        }

        /// <summary>
        /// The row to insert: what the caller sent, with a pointer in each file column that was
        /// sent a file. Empty until <see cref="MakePointersAsync"/>.
        /// </summary>
        public Dictionary<string, object?> Data { get; } = new(StringComparer.OrdinalIgnoreCase);

        private const string UploadTokenField = "uploadToken";

        /// <summary>Why a write with a token takes no name or type of its own.</summary>
        internal const string NamedAtTarget = "An uploaded file's name and content type are the ones its upload target was asked for with.";

        /// <summary>Reads which fields hold files. It reads no content: the caller is not yet authorized.</summary>
        public static FileInsert Bind(
            FileStorageService storage, IDbTable table, IDbModel model, IReadOnlyDictionary<string, object?> input)
        {
            var insert = new FileInsert(storage, table, model, input);
            var fileColumns = TableSchemaGenerator.InsertFileColumns(table);
            foreach (var (field, value) in input)
            {
                var column = fileColumns.FirstOrDefault(c => string.Equals(c.GraphQlName, field, StringComparison.OrdinalIgnoreCase));
                if (column is null || value is null)
                    continue;
                // The schema types the field FileContentInput, so anything else (a pointer's text
                // above all) is refused before execution; this refuses it whatever the schema says.
                if (value is not IReadOnlyDictionary<string, object?> file)
                    throw new BifrostExecutionError($"'{column.GraphQlName}' takes a file's content.");
                var content = file.GetValueOrDefault("content") as byte[];
                var token = file.GetValueOrDefault(UploadTokenField) as string;
                if (content is null == token is null)
                    throw new BifrostExecutionError($"'{column.GraphQlName}' takes a file's content or its uploadToken, one of the two.");
                var name = file.GetValueOrDefault("filename") as string;
                var contentType = file.GetValueOrDefault("contentType") as string;
                if (token is not null && (name is not null || contentType is not null))
                    throw new BifrostExecutionError(NamedAtTarget);
                insert._files.Add(new SentFile(field, column, content, token, name, contentType));
            }
            return insert;
        }

        /// <summary>
        /// Holds every file sent as content to its column's limits, so a bad second file never stores
        /// the first. An upload is held to them where it is measured (<see cref="MakePointersAsync"/>).
        /// </summary>
        public void CheckFiles()
        {
            foreach (var file in _files)
            {
                if (file.Content is null)
                    continue;
                FileStorageService.RefuseInlineContent(file.Column);
                if (file.Content.Length == 0)
                    throw new BifrostExecutionError("File content is required");
                try
                {
                    _storage.CheckLimits(_table, file.Column, _model, file.Content.Length, file.ContentType);
                }
                catch (InvalidOperationException ex) // No bucket is configured: the host's fault, not the caller's.
                {
                    throw FileStorageErrors.StorageFailed($"Storing the file of a new {Describe(file.Column)} failed", ex);
                }
            }
        }

        /// <summary>
        /// Makes each file's pointer (which hashes its bytes, or finds and measures its upload) and
        /// fills <see cref="Data"/>.
        /// </summary>
        public async Task MakePointersAsync(IBifrostContext bifrost, CancellationToken cancellationToken)
        {
            foreach (var (field, value) in _input)
                Data[field] = value;
            foreach (var file in _files)
            {
                if (file.Token is not null)
                {
                    file.Upload = await TokenUploads.For(_storage, bifrost.RequestServices).ResolveAsync(
                        _model, bifrost.ConnFactory, bifrost.UserContext, _table, file.Column, file.Token, cancellationToken);
                    file.Pointer = file.Upload.Pointer;
                }
                else
                    file.Pointer = _storage.NewRowPointer(_table, file.Column, _model, file.Content!, file.Name, file.ContentType);
                Data[file.Field] = file.Pointer;
            }
        }

        /// <summary>
        /// The input an operation id's fingerprint covers: as the caller sent it, with each file's
        /// bytes, or its upload token, as their hash. The pointers differ on every attempt, so they cannot be in it.
        /// </summary>
        public Dictionary<string, object?> FingerprintInput()
        {
            var input = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (field, value) in _input)
                input[field] = value;
            foreach (var file in _files)
                input[file.Field] = ((IReadOnlyDictionary<string, object?>)input[file.Field]!).ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value switch
                    {
                        byte[] bytes => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
                        string token when kv.Key == UploadTokenField => UploadToken.HashOf(token),
                        var other => other,
                    },
                    StringComparer.Ordinal);
            return input;
        }

        /// <summary>Runs the write, and removes what it stored when nothing committed names it.</summary>
        public async Task<object?> RunAsync(Func<Task<object?>> write)
        {
            object? result;
            try
            {
                result = await write();
            }
            catch (Exception ex) when (!_committed)
            {
                if (_rowWritten && !IsRollback(ex))
                    KeepStored(ex);
                else
                    await RemoveStoredAsync();
                throw;
            }
            finally
            {
                if (_committed)
                    foreach (var upload in Uploads)
                        await upload.DropStagedAsync();
            }
            // Another request with the same operation id won the claim: this one answers its row.
            if (!_committed)
                await RemoveStoredAsync();
            return result;
        }

        /// <summary>Stores every file, within <see cref="FileStorageService.InsertUploadTimeout"/> in all.</summary>
        public async Task StoreAsync(CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_storage.InsertUploadTimeout);
            foreach (var file in _files)
            {
                var pointer = file.Pointer ?? throw new InvalidOperationException("A file has no pointer yet.");
                if (file.Upload is null)
                    _started.Add((file.Column, pointer));
                try
                {
                    if (file.Upload is not null)
                    {
                        await file.Upload.CopyAsync(timeout.Token);
                        continue;
                    }
                    await _storage.StoreAsync(_table, file.Column, _model, pointer, file.Content!, timeout.Token);
                }
                // A timeout, ours or the provider's, is a cancellation too; only the request's is passed on.
                catch (Exception ex) when (ex is not BifrostExecutionError
                    && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    throw FileStorageErrors.StorageFailed($"Storing the file of a new {Describe(file.Column)} at '{pointer.FileKey}' failed", ex);
                }
            }
        }

        /// <summary>Uses every upload's token on the row's transaction.</summary>
        public async Task ClaimAsync(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
        {
            foreach (var upload in Uploads)
                await upload.ClaimAsync(connection, transaction, cancellationToken);
        }

        private IEnumerable<StagedUpload> Uploads => _files.Select(f => f.Upload).OfType<StagedUpload>();

        public void RowWritten() => _rowWritten = true;

        public void Committed() => _committed = true;

        /// <summary>
        /// Whether <paramref name="failure"/>, met once the row was written, is the database's own
        /// answer that it rolled the write back: a constraint checked at commit, a serialization
        /// failure or deadlock, an exception a deferred trigger raised. Anything else (a cancelled
        /// request, a broken connection, an error the driver does not explain) leaves the commit's
        /// outcome unknown: the server may have applied it.
        /// </summary>
        internal static bool IsRollback(Exception failure)
        {
            if (failure is BifrostExecutionError
                {
                    ErrorCode: BifrostExecutionError.ConflictCode or BifrostExecutionError.ForeignKeyViolationCode
                        or BifrostExecutionError.CheckViolationCode or BifrostExecutionError.ExclusionViolationCode
                        or BifrostExecutionError.SaveConflictCode
                })
                return true;
            for (Exception? current = failure; current is not null; current = current.InnerException)
            {
                // 40003 is statement_completion_unknown; the rest of class 40 is transaction_rollback.
                if (current is DbException { SqlState: { Length: 5 } state }
                    && (state.StartsWith("23", StringComparison.Ordinal) || state == "P0001"
                        || (state.StartsWith("40", StringComparison.Ordinal) && state != "40003")))
                    return true;
            }
            return false;
        }

        // A file no row names wastes space; a row whose file is gone has lost it. Keep the file.
        private void KeepStored(Exception failure)
        {
            foreach (var upload in Uploads)
                upload.KeepCopy(failure);
            foreach (var (column, pointer) in _started)
                BifrostErrorSink.Handled(nameof(FileInsert),
                    $"The commit of a new {Describe(column)} was interrupted, so its file {pointer.FileKey} was kept; " +
                    "it is unreferenced if the row does not exist", failure);
        }

        private async Task RemoveStoredAsync()
        {
            foreach (var upload in Uploads)
                await upload.DropCopyAsync();
            foreach (var (column, pointer) in _started)
            {
                try
                {
                    // Not the request's token: an aborted request still removes what it stored.
                    await _storage.DeleteFileAsync(_table, column, _model, pointer, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    // The write's own refusal is what the caller gets.
                    BifrostErrorSink.Handled(nameof(FileInsert),
                        $"Could not delete the file {pointer.FileKey} of a new {Describe(column)} after its insert failed; it remains in storage", ex);
                }
            }
        }

        private string Describe(ColumnDto column) => $"{_table.TableSchema}.{_table.DbName}.{column.ColumnName}";
    }
}
