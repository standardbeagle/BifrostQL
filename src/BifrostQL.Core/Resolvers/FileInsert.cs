using System.ComponentModel;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// One <c>&lt;table&gt;(insertWithFiles: …)</c>: an insert whose file columns arrive as file
    /// contents. It puts a server-made pointer in each file column, so the row is inserted by the
    /// ordinary pipeline with nothing left to update, and stores the bytes from inside that
    /// insert's transaction (<see cref="IInsertContent"/>).
    ///
    /// <para><b>Order.</b> The transformer chain (policy, tenant, validation, audit) and the
    /// before-commit hooks pass the write first, then the bytes are stored, then the row is
    /// inserted and committed. A caller the chain refuses has stored nothing, and no row is
    /// visible to anyone before its bytes are stored. The transaction stays open while the bytes
    /// are stored.</para>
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
        private readonly List<(ColumnDto Column, FileMetadata Pointer, byte[] Content)> _files = new();
        // Files whose store was started: a provider that failed half way may have left bytes.
        private int _started;
        private bool _rowWritten;
        private bool _committed;

        private FileInsert(FileStorageService storage, IDbTable table, IDbModel model)
        {
            _storage = storage;
            _table = table;
            _model = model;
        }

        /// <summary>The row to insert, with a pointer in each file column that was sent a file.</summary>
        public Dictionary<string, object?> Data { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The input an operation id's fingerprint covers: as the caller sent it, with each file's
        /// bytes as their hash. The pointers differ on every attempt, so they cannot be in it.
        /// </summary>
        public Dictionary<string, object?> FingerprintInput { get; } = new(StringComparer.Ordinal);

        public static FileInsert Bind(
            FileStorageService storage, IDbTable table, IDbModel model, IReadOnlyDictionary<string, object?> input)
        {
            var insert = new FileInsert(storage, table, model);
            var fileColumns = TableSchemaGenerator.InsertFileColumns(table);
            foreach (var (field, value) in input)
            {
                var column = fileColumns.FirstOrDefault(c => string.Equals(c.GraphQlName, field, StringComparison.OrdinalIgnoreCase));
                insert.Data[field] = column is null || value is null ? value : insert.Add(column, value);
                insert.FingerprintInput[field] = column is null || value is null ? value : Hashed(value);
            }
            return insert;
        }

        private string Add(ColumnDto column, object value)
        {
            // The schema types the field FileContentInput, so anything else (a pointer's text
            // above all) is refused before execution; this refuses it whatever the schema says.
            if (value is not IReadOnlyDictionary<string, object?> file || file.GetValueOrDefault("content") is not byte[] content)
                throw new BifrostExecutionError($"'{column.GraphQlName}' takes a file's content.");
            var pointer = _storage.NewRowPointer(
                _table, column, _model, content, file.GetValueOrDefault("filename") as string, file.GetValueOrDefault("contentType") as string);
            _files.Add((column, pointer, content));
            return pointer.ToJson();
        }

        private static Dictionary<string, object?> Hashed(object file)
            => ((IReadOnlyDictionary<string, object?>)file).ToDictionary(
                kv => kv.Key,
                kv => kv.Value is byte[] bytes ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) : kv.Value,
                StringComparer.Ordinal);

        /// <summary>Runs the write, and removes what it stored when it did not commit.</summary>
        public async Task<object?> RunAsync(Func<Task<object?>> write)
        {
            try
            {
                return await write();
            }
            catch (Exception ex) when (!_committed)
            {
                if (_rowWritten && CommitMayHaveHappened(ex))
                    KeepStored(ex);
                else
                    await RemoveStoredAsync();
                throw;
            }
        }

        public async Task StoreAsync(CancellationToken cancellationToken)
        {
            foreach (var (column, pointer, content) in _files)
            {
                if (content.Length == 0)
                    throw new BifrostExecutionError("File content is required");
                _started++;
                try
                {
                    await _storage.StoreAsync(_table, column, _model, pointer, content, cancellationToken);
                }
                // A provider's own timeout is a cancellation too; only the request's is passed on.
                catch (Exception ex) when (ex is not BifrostExecutionError
                    && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
                {
                    throw FileStorageErrors.StorageFailed($"Storing the file of a new {Describe(column)} at '{pointer.FileKey}' failed", ex);
                }
            }
        }

        public void RowWritten() => _rowWritten = true;

        public void Committed() => _committed = true;

        /// <summary>
        /// Whether <paramref name="failure"/> leaves the commit's outcome unknown: the request was
        /// cancelled or the connection broke while the commit ran, so the server may have applied
        /// it. An answer from the database (a deferred constraint) is a rollback.
        /// </summary>
        internal static bool CommitMayHaveHappened(Exception failure)
        {
            for (Exception? current = failure; current is not null; current = current.InnerException)
            {
                // A socket error is a Win32Exception.
                if (current is OperationCanceledException or IOException or TimeoutException or Win32Exception)
                    return true;
            }
            return false;
        }

        // A file no row names wastes space; a row whose file is gone has lost it. Keep the file.
        private void KeepStored(Exception failure)
        {
            foreach (var (column, pointer, _) in _files.Take(_started))
                BifrostErrorSink.Handled(nameof(FileInsert),
                    $"The commit of a new {Describe(column)} was interrupted, so its file {pointer.FileKey} was kept; " +
                    "it is unreferenced if the row does not exist", failure);
        }

        private async Task RemoveStoredAsync()
        {
            foreach (var (column, pointer, _) in _files.Take(_started))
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
