using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Storage;
using GraphQL;
using GraphQL.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// GraphQL resolver for file download/query operations.
    /// Returns file metadata and URLs for accessing stored files.
    /// </summary>
    public sealed class FileDownloadResolver : IBifrostResolver, IFieldResolver
    {
        private readonly FileStorageService _storageService;

        public FileDownloadResolver(FileStorageService? storageService = null)
        {
            _storageService = storageService ?? new FileStorageService();
        }

        public async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
        {
            var bifrost = new BifrostContextAdapter(context);
            var model = bifrost.Model;

            // Get required arguments
            var tableName = context.GetArgument<string>("table");
            var columnName = context.GetArgument<string>("column");
            var recordId = context.GetArgument<string?>("recordId");
            var expirationMinutes = context.GetArgument<int?>("expirationMinutes") ?? 15;
            var disposition = context.GetArgument<string?>("disposition");
            var linkCaller = Auth.LinkRead.CallerOf(context.UserContext);

            if (string.IsNullOrWhiteSpace(tableName))
                throw linkCaller is null ? new BifrostExecutionError("Table name is required") : Auth.LinkRead.Refused();
            if (string.IsNullOrWhiteSpace(columnName))
                throw linkCaller is null ? new BifrostExecutionError("Column name is required") : Auth.LinkRead.Refused();

            // Resolve table and column. Client-name rule (M11-w): schema-qualified
            // resolves exactly, a bare name resolves only when unique across
            // schemas; ambiguity and unknown are the same sanitized miss. Positive
            // resolve: the throwing lookup's message embeds the caller-supplied
            // table name, which must never reach the wire (finding M31); the same
            // rule drops the name from the column-miss message.
            if (!model.TryGetTableFromClientName(tableName, out var table))
                throw linkCaller is not null ? Auth.LinkRead.Refused() : BifrostErrorSink.LookupMiss(
                    "The requested table was not found.",
                    $"File download table miss: '{tableName}'.",
                    nameof(FileDownloadResolver));
            // A link caller downloads only a file column of a link object, by its link value: the
            // same exact-match rule as its reads (LinkRead), never by primary key. A strict link
            // caller (auth on, not signed in) reaches nothing else.
            var linkColumn = Auth.LinkRead.ColumnFor(table);
            if (linkCaller is not null && (linkCaller.Strict || linkColumn is not null))
            {
                if (linkColumn is null
                    || !table.ColumnLookup.TryGetValue(columnName, out var linkFileColumn)
                    || !_storageService.IsFileStorageColumn(table, linkFileColumn, model))
                    throw Auth.LinkRead.Refused();
                return await ResolveLinkFileAsync(context, bifrost.ConnFactory, model, table, linkColumn,
                    linkFileColumn, expirationMinutes, disposition, bifrost.Endpoint);
            }

            if (string.IsNullOrWhiteSpace(recordId))
                throw new BifrostExecutionError("Record ID is required");

            if (!table.ColumnLookup.TryGetValue(columnName, out var column))
                throw new BifrostExecutionError($"Column '{columnName}' was not found on the requested table");

            // Verify this is a file storage column
            if (!_storageService.IsFileStorageColumn(table, column, model))
            {
                throw new BifrostExecutionError($"Column '{columnName}' is not configured for file storage");
            }

            // Apply the same filter-transformer pipeline normal reads use
            // (tenant isolation, soft-delete, row-scope policy) so a caller
            // cannot download another tenant's or a soft-deleted row's file by
            // guessing/supplying its primary key.
            var chain = await GetReadChainAsync(context, table, column, model);

            // Get file metadata from database. The chain projects the stored value, so a column
            // masked for this caller answers exactly as an empty one does.
            var metadataJson = chain.ProjectValue(column.DbName, await GetFileMetadataFromDatabase(
                bifrost.ConnFactory, model.TypeMapper, table, column, recordId, chain.RowFilter))?.ToString();
            if (string.IsNullOrWhiteSpace(metadataJson))
            {
                return null; // No file stored for this record, filtered out (not our tenant / soft-deleted), or masked
            }

            var fileMetadata = FileMetadata.FromJson(metadataJson);
            if (fileMetadata == null)
                // The column holds a non-empty value that is not parseable file metadata.
                // Returning null here would masquerade a corrupt pointer as "no file",
                // diverging from the delete path which fails fast. Surface the corruption.
                throw new BifrostExecutionError(
                    $"File metadata for '{table.DbName}.{column.ColumnName}' record '{recordId}' " +
                    "could not be parsed; the stored file reference is corrupt.");

            return await DescribeAsync(context, bifrost.Endpoint, table, column, model, fileMetadata, expirationMinutes, disposition);
        }

        /// <summary>
        /// The download answer for one stored file: its metadata and a short-lived access URL,
        /// clamped to the column's configured expiry ceiling. With a disposition the URL is one a
        /// browser opens with no session; the read of the row above is what it was issued on.
        /// </summary>
        private async ValueTask<FileDownloadResult> DescribeAsync(
            IBifrostFieldContext context, string? endpoint, IDbTable table, ColumnDto column, IDbModel model,
            FileMetadata fileMetadata, int expirationMinutes, string? disposition)
        {
            // Clamp the caller-supplied expiry to the bucket's configured
            // ceiling before it is used anywhere: unclamped, int.MaxValue
            // overflowed DateTime.AddMinutes into an unmapped
            // ArgumentOutOfRangeException, and large values ran past the
            // SigV4 7-day signature maximum (finding M25). The same clamped
            // value drives both the URL and the reported ExpiresAt.
            var effectiveExpiration = _storageService.ClampUrlExpirationMinutes(
                table, column, model, expirationMinutes);

            // Generate presigned URL for access. The storage target always
            // comes from the column's configuration, never from the
            // row-persisted metadata (see FileStorageService).
            var time = context.RequestServices?.GetService<TimeProvider>() ?? TimeProvider.System;
            var lifetime = TimeSpan.FromMinutes(effectiveExpiration);
            var expiresAt = time.GetUtcNow() + lifetime;
            var accessUrl = disposition is null
                ? await _storageService.GetFileUrlAsync(
                    table, column, model, fileMetadata, effectiveExpiration, context.CancellationToken)
                : await new Storage.DirectTransfer.DirectDownloads(_storageService).AddressAsync(
                    context.RequestServices?.GetService<Storage.DirectTransfer.IDirectTransferRoutes>(), endpoint,
                    table, column, model, fileMetadata, inline: disposition == "INLINE",
                    context.UserContext.TryGetValue(MetadataKeys.Auth.DefaultUserIdContextKey, out var caller) ? caller?.ToString() : null,
                    expiresAt, lifetime, context.CancellationToken);

            // Return file info
            return new FileDownloadResult
            {
                FileKey = fileMetadata.FileKey,
                OriginalName = fileMetadata.OriginalName,
                ContentType = fileMetadata.ContentType,
                Size = fileMetadata.Size,
                AccessUrl = accessUrl,
                UploadedAt = fileMetadata.UploadedAt,
                ExpiresAt = expiresAt.UtcDateTime
            };
        }

        /// <summary>
        /// A link caller's download from a link object: the row is found by the link value
        /// (<c>link</c>, at least <see cref="Auth.LinkRead.MinimumValueLength"/> characters), plus the
        /// object's id column (<c>id</c>) when the value alone names several rows. The stored link
        /// value is compared with the presented one exactly and in constant time; a miss answers
        /// null, as a missing file does. The link value never appears in an error or a log.
        /// </summary>
        private async ValueTask<object?> ResolveLinkFileAsync(
            IBifrostFieldContext context, IDbConnFactory connFactory, IDbModel model, IDbTable table,
            ColumnDto linkColumn, ColumnDto fileColumn, int expirationMinutes, string? disposition, string? endpoint)
        {
            if (context.GetArgument<string?>("recordId") is not null)
                throw Auth.LinkRead.Refused();
            var presented = context.GetArgument<string?>("link");
            if (presented is null || presented.Length < Auth.LinkRead.MinimumValueLength)
                throw Auth.LinkRead.Refused();
            var id = context.GetArgument<string?>("id");
            ColumnDto? idColumn = null;
            if (id is not null)
                idColumn = IdColumnOf(table) ?? throw Auth.LinkRead.Refused();

            // The row scope comes from the read funnel, as for a link read: the link value, ANDed
            // with every transformer that does not bind an identity (soft-delete, a host's own
            // row filter). A link caller never reaches a row a link read of the object would not.
            var chain = await TableReadChain.ForAsync(
                context.RequestServices, model, table, context.UserContext, ReadProjection.Client,
                QueryType.Single, cancellationToken: context.CancellationToken,
                requestFilter: TableFilterFactory.Equals(table, linkColumn.ColumnName, presented));
            chain.AssertReadable(new[] { fileColumn.DbName });
            var rowFilter = chain.RowFilter ?? throw Auth.LinkRead.Refused();

            var dialect = connFactory.Dialect;
            var sqlParameters = new SqlParameterCollection();
            var where = $"({rowFilter.RenderForMutation(dialect, sqlParameters).Sql})";
            var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (idColumn is not null)
            {
                where += $" AND {dialect.EscapeIdentifier(idColumn.ColumnName)} = @link_row_id";
                parameters["link_row_id"] = Auth.ContextValueCoercer.ConvertToClrType(model.TypeMapper, id!, idColumn);
            }

            var found = new List<(object? Link, object? File)>(2);
            await using (var conn = connFactory.GetConnection())
            {
                try
                {
                    await conn.OpenAsync(context.CancellationToken);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        $"SELECT {dialect.EscapeIdentifier(linkColumn.ColumnName)}, {dialect.EscapeIdentifier(fileColumn.ColumnName)} " +
                        $"FROM {dialect.TableReference(table.TableSchema, table.DbName)} WHERE {where}";
                    DbParameterBinder.AddParameters(cmd, parameters);
                    DbParameterBinder.AddExtraParameters(cmd, sqlParameters.Parameters);
                    await using var reader = await cmd.ExecuteReaderAsync(context.CancellationToken);
                    // Two rows are enough to know the value names more than one.
                    while (found.Count < 2 && await reader.ReadAsync(context.CancellationToken))
                        found.Add((reader.IsDBNull(0) ? null : reader.GetValue(0), reader.IsDBNull(1) ? null : reader.GetValue(1)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not BifrostExecutionError)
                {
                    throw BifrostExecutionError.FromDatabaseException(ex);
                }
            }

            if (found.Count == 0)
                return null;
            // Both rows are compared before deciding, so the time taken does not depend on which matched.
            var matches = found.Select(row => Auth.LinkRead.ValueMatches(presented, row.Link)).ToList();
            if (matches.Contains(false))
                return null;
            if (found.Count > 1)
                throw new BifrostExecutionError(
                    "The link names more than one row of this object; pass the row's id as well.")
                { ErrorCode = BifrostExecutionError.AccessDeniedCode };

            var metadataJson = chain.ProjectValue(fileColumn.DbName, found[0].File)?.ToString();
            if (string.IsNullOrWhiteSpace(metadataJson))
                return null;
            var fileMetadata = FileMetadata.FromJson(metadataJson)
                ?? throw new BifrostExecutionError("The stored file reference is corrupt.");
            return await DescribeAsync(context, endpoint, table, fileColumn, model, fileMetadata, expirationMinutes, disposition);
        }

        /// <summary>
        /// The column a link download's <c>id</c> names: the object's single key column, else its
        /// column named <c>id</c> (a view has no key). Null when it has neither.
        /// </summary>
        private static ColumnDto? IdColumnOf(IDbTable table)
        {
            var keys = table.KeyColumns.ToList();
            if (keys.Count == 1)
                return keys[0];
            return table.ColumnLookup.TryGetValue("id", out var id) ? id : null;
        }

        ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
        {
            return ResolveAsync(new BifrostFieldContextAdapter(context));
        }

        /// <summary>
        /// Applies the shared read chain for this table: the combined
        /// tenant/soft-delete/row-scope-policy filter, the column read guard for the
        /// file column being returned, and the column FILTER guard for the key columns
        /// this resolver puts in its own WHERE clause. The stored value then goes through
        /// <see cref="TableReadChain.ProjectValue"/>: the read guard passes a masked column.
        ///
        /// The key-column assertion is why this goes through <see cref="TableReadChain"/>
        /// rather than calling the guards here: this was the fourth independent copy of
        /// the read chain in the codebase, and — like the other three — it had drifted,
        /// running the read guard but never <see cref="IColumnFilterGuard"/> on the
        /// columns it filters by. Guard decisions belong to the guards, in one place
        /// (protocol-adapter-security invariant 4 / invariant 10's single funnel).
        /// </summary>
        private static async ValueTask<TableReadChain> GetReadChainAsync(
            IBifrostFieldContext context, IDbTable table, ColumnDto column, IDbModel model)
        {
            var chain = await TableReadChain.ForAsync(
                context.RequestServices, model, table, context.UserContext,
                ReadProjection.Client, QueryType.Single);

            chain.AssertReadable(new[] { column.DbName });
            chain.AssertPredicateColumns(table.KeyColumns.Select(k => k.DbName));

            return chain;
        }

        private static async Task<string?> GetFileMetadataFromDatabase(
            IDbConnFactory conFactory,
            ITypeMapper typeMapper,
            IDbTable table,
            ColumnDto column,
            string recordId,
            TableFilter? additionalFilter)
        {
            await using var conn = conFactory.GetConnection();
            try
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();

                var dialect = conFactory.Dialect;
                var tableRef = dialect.TableReference(table.TableSchema, table.DbName);

                // Decode recordId into one value per key column (composite-key safe;
                // never the same scalar broadcast across every key column).
                var keyData = FileRecordKey.BuildKeyData(table, typeMapper, recordId);

                var whereClause = string.Join(" AND ", keyData.Keys.Select(k =>
                    $"{dialect.EscapeIdentifier(k)} = @{k}"));

                var parameters = new SqlParameterCollection();
                var filterSuffix = "";
                IReadOnlyList<SqlParameterInfo> filterParams = Array.Empty<SqlParameterInfo>();
                if (additionalFilter != null)
                {
                    var rendered = additionalFilter.RenderForMutation(dialect, parameters);
                    filterSuffix = $" AND ({rendered.Sql})";
                    filterParams = parameters.Parameters;
                }

                cmd.CommandText = $"SELECT {dialect.EscapeIdentifier(column.ColumnName)} FROM {tableRef} WHERE {whereClause}{filterSuffix}";

                DbParameterBinder.AddParameters(cmd, keyData);
                DbParameterBinder.AddExtraParameters(cmd, filterParams);

                var result = await cmd.ExecuteScalarAsync();
                return result is null or DBNull ? null : result.ToString();
            }
            catch (BifrostExecutionError)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw BifrostExecutionError.FromDatabaseException(ex);
            }
        }
    }

    /// <summary>
    /// Result of a file download/query operation
    /// </summary>
    public sealed class FileDownloadResult
    {
        public string? FileKey { get; set; }
        public string? OriginalName { get; set; }
        public string? ContentType { get; set; }
        public long Size { get; set; }
        public string? AccessUrl { get; set; }
        public DateTime UploadedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
    }
}
