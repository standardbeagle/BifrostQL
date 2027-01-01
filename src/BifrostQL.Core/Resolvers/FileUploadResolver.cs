using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Storage.Transfers;
using GraphQL;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// GraphQL resolver for file upload operations.
    /// Uploads the content to storage and repoints the row's file column through
    /// the mutation pipeline.
    /// </summary>
    public sealed class FileUploadResolver : BifrostResolverBase
    {
        private readonly FileStorageService _storageService;

        public FileUploadResolver(FileStorageService? storageService = null)
        {
            _storageService = storageService ?? new FileStorageService();
        }

        public override async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
        {
            var bifrost = new BifrostContextAdapter(context);
            var model = bifrost.Model;

            // Get required arguments
            var tableName = context.GetArgument<string>("table");
            var columnName = context.GetArgument<string>("column");
            var recordId = context.GetArgument<string>("recordId");
            var fileContent = context.GetArgument<byte[]>("file");
            var uploadToken = context.GetArgument<string?>("uploadToken");
            var fileName = context.GetArgument<string>("filename");
            var contentType = context.GetArgument<string>("contentType");
            // The optimistic-concurrency token the row was read at, for a table that
            // declares one. Passed straight to the pipeline, which owns the guard.
            var concurrencyToken = context.GetArgument<string>("concurrencyToken");

            if (string.IsNullOrWhiteSpace(tableName))
                throw new BifrostExecutionError("Table name is required");
            if (string.IsNullOrWhiteSpace(columnName))
                throw new BifrostExecutionError("Column name is required");
            if (string.IsNullOrWhiteSpace(recordId))
                throw new BifrostExecutionError("Record ID is required");
            if (uploadToken is not null && fileContent is not null)
                throw new BifrostExecutionError("Send the file or its uploadToken, not both.");
            if (uploadToken is not null && (fileName is not null || contentType is not null))
                throw new BifrostExecutionError(FileInsert.NamedAtTarget);
            if (uploadToken is null && (fileContent == null || fileContent.Length == 0))
                throw new BifrostExecutionError("File content is required");

            // Resolve table and column. Client-name rule (M11-w): schema-qualified
            // resolves exactly, a bare name resolves only when unique across
            // schemas; ambiguity and unknown are the same sanitized miss. Positive
            // resolve: the throwing lookup's message embeds the caller-supplied
            // table name, which must never reach the wire (finding M31).
            if (!UnlistedTable.TryResolve(model, tableName, context.UserContext, out var table))
                throw BifrostErrorSink.LookupMiss(
                    UnlistedTable.NotFoundMessage,
                    $"File upload table miss: '{tableName}'.",
                    nameof(FileUploadResolver));

            try
            {
                return await ReplaceAsync(
                    context, bifrost, table, columnName, recordId, fileContent, uploadToken, fileName, contentType, concurrencyToken);
            }
            catch (Exception ex) when (UnlistedTable.Hides(ex, table, context.UserContext))
            {
                throw UnlistedTable.NotFound(table, ex.Message, nameof(FileUploadResolver));
            }
        }

        private async Task<FileUploadResult> ReplaceAsync(
            IBifrostFieldContext context, BifrostContextAdapter bifrost, IDbTable table, string columnName, string recordId,
            byte[]? fileContent, string? uploadToken, string? fileName, string? contentType, string? concurrencyToken)
        {
            var model = bifrost.Model;
            // A column miss names the column: the caller sent it, and a table they are not shown
            // answers as a missing one instead (UnlistedTable).
            if (!table.ColumnLookup.TryGetValue(columnName, out var column))
                throw new BifrostExecutionError($"Column '{columnName}' was not found on the requested table");

            // Verify this is a file storage column
            if (!_storageService.IsFileStorageColumn(table, column, model))
            {
                throw new BifrostExecutionError($"Column '{columnName}' is not configured for file storage");
            }

            // Decode recordId into one value per key column (composite-key safe;
            // never the same scalar broadcast across every key column).
            var keyData = FileRecordKey.BuildKeyData(table, model.TypeMapper, recordId);

            if (uploadToken is not null)
                return await UseUploadAsync(context, bifrost, table, column, keyData, uploadToken, concurrencyToken);

            // Confirm the row is visible to this caller BEFORE spending the upload,
            // through the same read chain a normal read applies. This is a cheap
            // pre-check, not the write gate: the pipeline below is the gate.
            var (rowVisible, _) = await FilePointerAccess.ReadPointerAsync(
                bifrost, table, column, keyData, context.CancellationToken);
            if (!rowVisible)
                throw new BifrostExecutionError("Record not found or not accessible on the requested table.");

            // The content goes to a FRESH random storage key, never to an address
            // derived from the caller's input: UploadFileAsync takes no storage-key
            // parameter, so the compensating delete below can only ever remove the
            // object this call just created, and an upload the pipeline goes on to
            // veto cannot have overwritten the row's existing content in place
            // (protocol-adapter-security invariant 8a).
            FileMetadata fileMetadata;
            try
            {
                fileMetadata = await _storageService.UploadFileAsync(
                    table, column, model, recordId, fileContent!, fileName, contentType,
                    cancellationToken: context.CancellationToken);
            }
            // As insertWithFiles answers it (FileInsert.StoreAsync); only the request's own cancellation is passed on.
            catch (Exception ex) when (ex is not BifrostExecutionError
                && !(ex is OperationCanceledException && context.CancellationToken.IsCancellationRequested))
            {
                throw FileStorageErrors.StorageFailed(
                    $"Storing the file of {table.TableSchema}.{table.DbName}.{column.ColumnName} failed", ex);
            }

            int affectedRows;
            try
            {
                affectedRows = await FilePointerAccess.WritePointerAsync(
                    context, bifrost, table, column, keyData, fileMetadata, concurrencyToken);
            }
            catch (BifrostExecutionError pending) when (pending.ErrorCode == ApprovalInterceptMutationHook.PendingApprovalCode)
            {
                // The approval gate did not reject the write, it DEFERRED it: a pending
                // change now holds this pointer as its intended payload. Reclaiming the
                // object here would leave the approver to apply a pointer to content that
                // no longer exists, so the object stays and the caller is told the change
                // is pending. An object left by a change that is later rejected is
                // unreferenced residue for out-of-band collection.
                throw;
            }
            catch
            {
                // Nothing committed, so the object this call uploaded is unreferenced.
                await TryDeleteOrphanBlobAsync(table, column, model, fileMetadata, context.CancellationToken);
                throw;
            }

            // Zero rows means the pipeline scoped the write away (row deleted,
            // reassigned or soft-deleted between the pre-check and the write). This is
            // the pipeline's REAL affected-row count, never its scalar return, which on
            // a single-key table is the KEY — inert for every nonzero key and wrong for
            // key value 0 (invariant 8b).
            if (affectedRows == 0)
            {
                await TryDeleteOrphanBlobAsync(table, column, model, fileMetadata, context.CancellationToken);
                throw new BifrostExecutionError("Record not found or not accessible on the requested table.");
            }

            // Re-upload orphans the previous object referenced by the row's prior
            // metadata; that cleanup is intentionally best-effort and out-of-band (a
            // stale row is impossible here because the pointer write above already
            // committed the new reference). See docs: orphaned objects from superseded
            // uploads are reclaimed by storage GC, not by this request path.

            return Result(fileMetadata);
        }

        /// <summary>
        /// Points the row at a file the store already has: the token is checked for this caller and
        /// column, the file measured and copied to a key of its own, and the token used in the
        /// transaction that writes the row. With an operation id (the request's
        /// <see cref="OperationIdConfig.Header"/>) the result is recorded in that transaction, and a
        /// retry answers it.
        /// </summary>
        private async Task<FileUploadResult> UseUploadAsync(
            IBifrostFieldContext context, BifrostContextAdapter bifrost, IDbTable table, ColumnDto column,
            Dictionary<string, object?> keyData, string uploadToken, string? concurrencyToken)
        {
            var (model, connFactory) = (bifrost.Model, bifrost.ConnFactory);
            var field = OperationIdExecution.FieldOf(context);
            var operationId = OperationIdExecution.Resolve(context, table);

            // Before anything is read or copied: the policy's own answer. The write asks it again.
            Authorize();
            if (await ReplayAsync() is { } answered)
                return answered;
            var (rowVisible, _) = await FilePointerAccess.ReadPointerAsync(bifrost, table, column, keyData, context.CancellationToken);
            // Here and below: a request with the same id that overlapped this one may have committed
            // since, and the row be gone from the caller's sight after that.
            if (!rowVisible)
                return await ReplayAsync()
                    ?? throw new BifrostExecutionError("Record not found or not accessible on the requested table.");
            try
            {
                var upload = await TokenUploads.For(_storageService, context.RequestServices).ResolveAsync(
                    model, connFactory, context.UserContext, table, column, uploadToken, context.CancellationToken);
                return Read(await upload.WriteAsync(
                    content => operationId is null ? WriteAsync(content, null) : RecordAsync(scope => WriteAsync(content, scope)),
                    context.CancellationToken));

                async Task<object?> WriteAsync(IStoredContent content, OperationWriteScope? scope)
                {
                    await FilePointerAccess.WritePointerAsync(
                        context, bifrost, table, column, keyData, upload.Pointer, concurrencyToken, content, scope);
                    return Written(upload.Pointer);
                }
            }
            // That request used the upload first, and may have removed its file while this one measured
            // or copied it.
            catch (BifrostExecutionError ex) when (ex.ErrorCode is FileStorageErrors.UploadTokenInvalidCode
                or FileStorageErrors.UploadIncompleteCode or FileStorageErrors.StorageFailedCode)
            {
                if (await ReplayAsync() is { } replayed)
                    return replayed;
                throw;
            }

            void Authorize() => OperationIdExecution.AuthorizeReplay(
                table, model.TypeMapper, MutationAction.Update,
                new Dictionary<string, object?>(keyData, StringComparer.OrdinalIgnoreCase) { [column.ColumnName] = "" }, null, context.UserContext);

            // The recorded answer of this operation id, or null when it has none.
            async Task<FileUploadResult?> ReplayAsync()
                => operationId is not null && await OperationIdExecution.IsRecordedAsync(
                    model, connFactory, context.UserContext, operationId, field, context.CancellationToken)
                    ? Read(await RecordAsync(_ => throw RecordGone()))
                    : null;

            Task<object?> RecordAsync(Func<OperationWriteScope, Task<object?>> write) => OperationIdExecution.ExecuteAsync(
                model, connFactory, context.UserContext, operationId!, field,
                OperationFingerprint.Of(table, "_fileUpload", keyData, new Dictionary<string, object?>
                {
                    ["column"] = column.DbName,
                    ["uploadToken"] = UploadToken.HashOf(uploadToken),
                    ["concurrencyToken"] = concurrencyToken,
                }),
                Authorize, write, context.CancellationToken);

            static BifrostExecutionError RecordGone()
                => new("This operation id's record was removed while it was read. Send the write again.");
        }

        // What an operation id records of a write, and the answer read back from it: the same for the
        // write and for its replay.
        private static Dictionary<string, object?> Written(FileMetadata file) => new(StringComparer.OrdinalIgnoreCase)
        {
            ["fileKey"] = file.FileKey,
            ["originalName"] = file.OriginalName,
            ["contentType"] = file.ContentType,
            ["size"] = file.Size,
            ["uploadedAt"] = file.UploadedAt.ToString("O", CultureInfo.InvariantCulture),
        };

        private static FileUploadResult Read(object? recorded)
        {
            var written = (IDictionary<string, object?>)recorded!;
            return Result(new FileMetadata
            {
                FileKey = (string)written["fileKey"]!,
                OriginalName = written["originalName"] as string,
                ContentType = written["contentType"] as string,
                Size = Convert.ToInt64(written["size"], CultureInfo.InvariantCulture),
                UploadedAt = DateTime.Parse(
                    (string)written["uploadedAt"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            });
        }

        private static FileUploadResult Result(FileMetadata fileMetadata) => new()
        {
            Success = true,
            FileKey = fileMetadata.FileKey,
            OriginalName = fileMetadata.OriginalName,
            ContentType = fileMetadata.ContentType,
            Size = fileMetadata.Size,
            UploadedAt = fileMetadata.UploadedAt,
        };

        /// <summary>
        /// Best-effort cleanup of an object that was just uploaded but whose
        /// corresponding row write failed or affected zero rows, so a rejected
        /// upload does not leave an orphan in storage. A failure here is logged, not
        /// thrown: the caller is already about to raise the original error, and a cleanup
        /// failure must not mask it, but an orphan left in storage must not go unnoticed.
        /// </summary>
        private async Task TryDeleteOrphanBlobAsync(
            IDbTable table, ColumnDto column, IDbModel model, FileMetadata fileMetadata, CancellationToken cancellationToken)
        {
            try
            {
                await _storageService.DeleteFileAsync(table, column, model, fileMetadata, cancellationToken);
            }
            catch (Exception ex)
            {
                // The original failure is what surfaces to the caller.
                BifrostErrorSink.Handled(nameof(FileUploadResolver),
                    $"Could not delete orphaned upload {fileMetadata.FileKey} for {table.TableSchema}.{table.DbName}.{column.ColumnName} after its row write failed; it remains in storage",
                    ex);
            }
        }
    }

    /// <summary>
    /// Result of a file upload operation
    /// </summary>
    public sealed class FileUploadResult
    {
        public bool Success { get; set; }
        public string? FileKey { get; set; }
        public string? OriginalName { get; set; }
        public string? ContentType { get; set; }
        public long Size { get; set; }
        public DateTime UploadedAt { get; set; }
    }
}
