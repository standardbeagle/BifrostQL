using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;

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
    /// </summary>
    internal sealed class FileInsert : IInsertContent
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

        private sealed record SentFile(string Field, ColumnDto Column, byte[] Content, string? Name, string? ContentType)
        {
            public FileMetadata? Pointer { get; set; }
        }

        /// <summary>
        /// The row to insert: what the caller sent, with a pointer in each file column that was
        /// sent a file. Empty until <see cref="MakePointers"/>.
        /// </summary>
        public Dictionary<string, object?> Data { get; } = new(StringComparer.OrdinalIgnoreCase);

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
                if (value is not IReadOnlyDictionary<string, object?> file || file.GetValueOrDefault("content") is not byte[] content)
                    throw new BifrostExecutionError($"'{column.GraphQlName}' takes a file's content.");
                insert._files.Add(new SentFile(
                    field, column, content, file.GetValueOrDefault("filename") as string, file.GetValueOrDefault("contentType") as string));
            }
            return insert;
        }

        /// <summary>Holds every file to its column's limits, so a bad second file never stores the first.</summary>
        public void CheckFiles()
        {
            foreach (var file in _files)
            {
                if (file.Content.Length == 0)
                    throw new BifrostExecutionError("File content is required");
                _storage.CheckLimits(_table, file.Column, _model, file.Content.Length, file.ContentType);
            }
        }

        /// <summary>Makes each file's pointer (which hashes its bytes) and fills <see cref="Data"/>.</summary>
        public void MakePointers()
        {
            foreach (var (field, value) in _input)
                Data[field] = value;
            foreach (var file in _files)
            {
                file.Pointer = _storage.NewRowPointer(_table, file.Column, _model, file.Content, file.Name, file.ContentType);
                Data[file.Field] = file.Pointer.ToJson();
            }
        }

        /// <summary>
        /// The input an operation id's fingerprint covers: as the caller sent it, with each file's
        /// bytes as their hash. The pointers differ on every attempt, so they cannot be in it.
        /// </summary>
        public Dictionary<string, object?> FingerprintInput()
        {
            var input = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (field, value) in _input)
                input[field] = value;
            foreach (var file in _files)
                input[file.Field] = ((IReadOnlyDictionary<string, object?>)input[file.Field]!).ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value is byte[] bytes ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) : kv.Value,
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
                _started.Add((file.Column, pointer));
                try
                {
                    await _storage.StoreAsync(_table, file.Column, _model, pointer, file.Content, timeout.Token);
                }
                // A timeout, ours or the provider's, is a cancellation too; only the request's is passed on.
                catch (Exception ex) when (ex is not BifrostExecutionError
                    && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    throw FileStorageErrors.StorageFailed($"Storing the file of a new {Describe(file.Column)} at '{pointer.FileKey}' failed", ex);
                }
            }
        }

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
            foreach (var (column, pointer) in _started)
                BifrostErrorSink.Handled(nameof(FileInsert),
                    $"The commit of a new {Describe(column)} was interrupted, so its file {pointer.FileKey} was kept; " +
                    "it is unreferenced if the row does not exist", failure);
        }

        private async Task RemoveStoredAsync()
        {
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
