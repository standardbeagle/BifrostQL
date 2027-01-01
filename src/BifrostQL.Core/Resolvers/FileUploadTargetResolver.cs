using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.OperationId;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.Transfers;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Resolves <c>_fileUploadTarget</c>: where a client sends one file's bytes for an
    /// column that declares <c>upload</c>. It writes no row, so it checks what it can before one exists: the
    /// table's create action (or the named row's visibility and update action), the write rules of the
    /// column, and the file's size and type. Whether the caller may write the table at all is judged
    /// first, with one answer, so a caller who may not learns nothing about its columns or rows. The
    /// write that uses the token runs every check of a normal write; this one only keeps a refused
    /// caller from sending a file first.
    /// </summary>
    public sealed class FileUploadTargetResolver : BifrostResolverBase
    {
        private const int MaxFileNameLength = 255;
        private const int MaxContentTypeLength = 127;
        private const string DefaultContentType = "application/octet-stream";

        private readonly FileStorageService _storageService;

        public FileUploadTargetResolver(FileStorageService? storageService = null)
        {
            _storageService = storageService ?? new FileStorageService();
        }

        public override async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
        {
            var bifrost = new BifrostContextAdapter(context);
            var model = bifrost.Model;
            var tableName = context.GetArgument<string>("table") ?? "";
            var columnName = context.GetArgument<string>("column") ?? "";
            var fileName = FileName(context.GetArgument<string?>("filename"));
            var contentType = ContentType(context.GetArgument<string?>("contentType"));
            var size = context.GetArgument<int>("size");
            var recordId = context.GetArgument<string?>("recordId");
            if (size <= 0)
                throw new BifrostExecutionError("size must be the file's length in bytes, at least 1.");

            if (!UnlistedTable.TryResolve(model, tableName, context.UserContext, out var table))
                throw BifrostErrorSink.LookupMiss(
                    UnlistedTable.NotFoundMessage,
                    $"Upload target table miss: '{tableName}'.",
                    nameof(FileUploadTargetResolver));

            try
            {
                return await IssueAsync(context, bifrost, table, columnName, recordId, fileName, contentType, size);
            }
            catch (Exception ex) when (UnlistedTable.Hides(ex, table, context.UserContext))
            {
                throw UnlistedTable.NotFound(table, ex.Message, nameof(FileUploadTargetResolver));
            }
        }

        private async Task<FileUploadTargetResult> IssueAsync(
            IBifrostFieldContext context, BifrostContextAdapter bifrost, IDbTable table, string columnName,
            string? recordId, string? fileName, string contentType, int size)
        {
            await AuthorizeTableAsync(context, bifrost, table, creating: recordId is null);
            if (!table.ColumnLookup.TryGetValue(columnName, out var column))
                throw BifrostErrorSink.LookupMiss(
                    "The column was not found on the requested table.",
                    $"Upload target column miss on {table.TableSchema}.{table.DbName}: '{columnName}'.",
                    nameof(FileUploadTargetResolver));

            if (!FileTransfers.TakesTokens(column))
                throw FileStorageErrors.TransferUnavailable("This column takes its file in the write itself, not through an upload target.");
            await AuthorizeColumnAsync(context, bifrost, table, column, recordId);

            var target = await TokenUploads.For(_storageService, context.RequestServices).IssueAsync(
                bifrost.Model, bifrost.ConnFactory, context.UserContext, context.RequestServices?.GetService<ITransferRoutes>(),
                table, column, fileName, contentType, size, context.CancellationToken);
            return new FileUploadTargetResult
            {
                UploadUrl = target.Url,
                Method = "PUT",
                Headers = target.Headers.ToDictionary(h => h.Key, h => (object?)h.Value, StringComparer.OrdinalIgnoreCase),
                UploadToken = target.Token,
                ExpiresAt = target.ExpiresAt.UtcDateTime,
            };
        }

        /// <summary>
        /// What the write path refuses whatever the row and the column: a history table, a missing
        /// grant, the policy's table action, a caller without the tenant the table is scoped by.
        /// </summary>
        private static async Task AuthorizeTableAsync(
            IBifrostFieldContext context, BifrostContextAdapter bifrost, IDbTable table, bool creating)
        {
            try
            {
                TableMutationPipeline.GuardNotHistoryTarget(table, bifrost.Model, creating ? MutationType.Insert : MutationType.Update);
                if (!table.LoginGrants.Allows(creating ? PolicyAction.Create : PolicyAction.Update))
                    throw Refused();
                PolicyMutationTransformer.Refuse(
                    table, bifrost.Model.TypeMapper, creating ? MutationType.Insert : MutationType.Update, new(),
                    bifrost.UserContext, mutationState: null)?.ThrowIfDenied();
                await TenantMutationTransformer.CallerScopeAsync(table, new MutationTransformContext
                {
                    Model = bifrost.Model,
                    UserContext = bifrost.UserContext,
                    Services = context.RequestServices,
                    CancellationToken = context.CancellationToken,
                });
            }
            catch (BifrostExecutionError ex) when (ex.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            {
                throw Refused();
            }

            static BifrostExecutionError Refused()
                => new("You may not write this file.") { ErrorCode = BifrostExecutionError.AccessDeniedCode };
        }

        private static async Task AuthorizeColumnAsync(
            IBifrostFieldContext context, BifrostContextAdapter bifrost, IDbTable table, ColumnDto column, string? recordId)
        {
            var creating = recordId is null;
            var input = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!creating)
            {
                if (string.IsNullOrWhiteSpace(recordId))
                    throw new BifrostExecutionError("recordId must name a row; leave it out for a row to be created.");
                foreach (var (key, value) in FileRecordKey.BuildKeyData(table, bifrost.Model.TypeMapper, recordId))
                    input[key] = value;
                var (visible, _) = await FilePointerAccess.ReadPointerAsync(bifrost, table, column, input, context.CancellationToken);
                if (!visible)
                    throw new BifrostExecutionError("Record not found or not accessible on the requested table.");
            }
            else if (!TableSchemaGenerator.InsertFileColumns(table).Contains(column))
                throw new BifrostExecutionError("The column cannot be set on a new row.") { ErrorCode = BifrostExecutionError.AccessDeniedCode };

            input[column.ColumnName] = "";
            OperationIdExecution.AuthorizeReplay(
                table, bifrost.Model.TypeMapper, creating ? MutationAction.Insert : MutationAction.Update, input, null, context.UserContext);
        }

        private static string? FileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            if (name.Length > MaxFileNameLength || name.Any(char.IsControl))
                throw new BifrostExecutionError($"filename must be at most {MaxFileNameLength} characters, without control characters.");
            return name;
        }

        /// <summary>
        /// A bare <c>type/subtype</c>. The value is signed into a request header and later answered as
        /// one, so nothing else a header could carry (parameters, separators, line breaks) is taken.
        /// </summary>
        private static string ContentType(string? contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType))
                return DefaultContentType;
            var parts = contentType.Split('/');
            if (contentType.Length > MaxContentTypeLength || parts.Length != 2 || !parts.All(IsToken))
                throw new BifrostExecutionError("contentType must be a plain type such as image/png, without parameters.");
            return contentType.ToLowerInvariant();
        }

        private static bool IsToken(string part)
            => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-' or '_' or '!' or '#' or '$' or '&' or '^');
    }

    /// <summary>What <c>_fileUploadTarget</c> answers.</summary>
    public sealed class FileUploadTargetResult
    {
        public string UploadUrl { get; set; } = "";
        public string Method { get; set; } = "";
        public IReadOnlyDictionary<string, object?> Headers { get; set; } = new Dictionary<string, object?>();
        public string UploadToken { get; set; } = "";
        public DateTime ExpiresAt { get; set; }
    }
}
