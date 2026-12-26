using System.Net;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.DirectTransfer;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server.Transfers
{
    /// <summary>The most either transfer route does at once and for how long.</summary>
    /// <param name="MaxUploads">Uploads at once, over all callers.</param>
    /// <param name="MaxDownloads">Downloads at once, over all callers.</param>
    /// <param name="Deadline">How long one request may take from its first byte to its last.</param>
    internal sealed record DirectTransferLimits(int MaxUploads, int MaxDownloads, TimeSpan Deadline)
    {
        public static readonly DirectTransferLimits Default = new(MaxUploads: 32, MaxDownloads: 64, TimeSpan.FromMinutes(10));
    }

    /// <summary>
    /// The two routes direct transfers use when the store has no address of its own (the local
    /// provider): <c>PUT /_upload/&lt;secret&gt;</c> takes one file, <c>GET /_blob?s=&lt;seal&gt;</c>
    /// serves one. Neither takes a session: the address is the permission, given to a caller whose
    /// own was checked. They sit ahead of the login gate for that reason, and answer everything they
    /// refuse with one 404, so an address tells nothing about others.
    ///
    /// <para>A request takes a slot before any lookup and is cut off at a deadline. An upload may
    /// send exactly the bytes that were declared for it, counted as they arrive.</para>
    /// </summary>
    internal sealed class DirectTransferMiddleware
    {
        private sealed class Slots(int max) : ProtocolConnectionLimiter(max);

        private static readonly FileStorageService Storage = new();

        private readonly RequestDelegate _next;
        private readonly PathCache<Inputs> _endpoints;
        private readonly DirectTransferRoutes _routes;
        private readonly TimeProvider _time;
        private readonly DirectTransferLimits _limits;
        private readonly ILogger<DirectTransferMiddleware> _logger;
        private readonly Slots _uploads;
        private readonly Slots _downloads;

        public DirectTransferMiddleware(
            RequestDelegate next, PathCache<Inputs> endpoints, DirectTransferRoutes routes,
            DirectTransferLimits limits, ILogger<DirectTransferMiddleware> logger, TimeProvider? time = null)
        {
            _next = next;
            _endpoints = endpoints;
            _routes = routes;
            _time = time ?? TimeProvider.System;
            _limits = limits;
            _logger = logger;
            _uploads = new Slots(limits.MaxUploads);
            _downloads = new Slots(limits.MaxDownloads);
        }

        /// <summary>Mounts both routes when the host registered them (<c>AddBifrostQL</c>, <c>AddBifrostEndpoints</c>).</summary>
        public static void Map(IApplicationBuilder app)
        {
            if (app.ApplicationServices.GetService<DirectTransferRoutes>() is null)
                return;
            app.UseMiddleware<DirectTransferMiddleware>();
        }

        public Task InvokeAsync(HttpContext context)
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments(DirectTransferRoutes.UploadPath, StringComparison.Ordinal, out var secret))
                return RunAsync(context, _uploads, HttpMethods.IsPut(context.Request.Method), token => ReceiveAsync(context, secret.Value, token));
            // A blob address with no seal is a row's (BifrostBlobMiddleware), which has a session.
            if (path.Equals(DirectTransferRoutes.DownloadPath, StringComparison.Ordinal)
                && context.Request.Query.ContainsKey(DirectTransferRoutes.SealParameter))
                return RunAsync(context, _downloads, HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method),
                    token => ServeAsync(context, token));
            // The GraphQL endpoint is a branch, whose path base holds its own path too; an address made
            // in it starts with the base these routes are mounted under.
            context.Items[DirectTransferRoutes.PathBaseItemKey] = context.Request.PathBase.Value;
            return _next(context);
        }

        private async Task RunAsync(HttpContext context, Slots slots, bool methodFits, Func<CancellationToken, Task> run)
        {
            var response = context.Response;
            response.Headers.CacheControl = "private, no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            if (!methodFits)
            {
                await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                return;
            }
            if (!slots.TryAcquire())
            {
                response.Headers.RetryAfter = "5";
                await AnswerAsync(context, HttpStatusCode.ServiceUnavailable, "Too many transfers are running. Try again in a moment.");
                return;
            }
            try
            {
                using var deadline = new CancellationTokenSource(_limits.Deadline, _time);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, context.RequestAborted);
                try
                {
                    await run(either.Token);
                }
                catch (Exception) when (context.RequestAborted.IsCancellationRequested)
                {
                    // Nobody is left to answer.
                }
                catch (Exception) when (deadline.IsCancellationRequested)
                {
                    await AnswerAsync(context, HttpStatusCode.RequestTimeout, "The transfer took too long.");
                }
                catch (BadHttpRequestException ex)
                {
                    // The server's own refusal of the body (too large, too slow, malformed).
                    await AnswerAsync(context, (HttpStatusCode)ex.StatusCode, "The request body was refused.");
                }
                catch (Exception ex)
                {
                    var error = BifrostErrorSink.ServerFault("The transfer failed.", "A direct transfer faulted.",
                        $"{nameof(DirectTransferMiddleware)}.{nameof(InvokeAsync)}", ex);
                    await AnswerAsync(context, HttpStatusCode.InternalServerError, error.Message);
                }
            }
            finally
            {
                slots.Release();
            }
        }

        private const string NotFound = "Not found.";

        private async Task ReceiveAsync(HttpContext context, string? path, CancellationToken cancellationToken)
        {
            var secret = path is { Length: > 1 } ? path[1..] : null;
            var upload = UploadToken.IsWellFormed(secret) ? await FindUploadAsync(secret!, cancellationToken) : null;
            if (upload is null)
            {
                await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                return;
            }
            var request = context.Request;
            if (!string.Equals(request.ContentType, upload.ContentType, StringComparison.OrdinalIgnoreCase))
            {
                await AnswerAsync(context, HttpStatusCode.UnsupportedMediaType, "Send the file with the Content-Type of its upload target.");
                return;
            }
            // A body with no declared length is held to the same size as it arrives.
            if (request.ContentLength is { } declared && declared != upload.Size)
            {
                await RefuseSizeAsync(context, upload);
                return;
            }
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = upload.Size + 1;
            if (!await upload.ReceiveAsync(request.Body, cancellationToken))
            {
                await RefuseSizeAsync(context, upload);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }

        private static Task RefuseSizeAsync(HttpContext context, HostedUpload upload)
            => AnswerAsync(context, HttpStatusCode.BadRequest, $"The body must be exactly the {upload.Size} bytes the upload target was asked for.");

        // The secret names its record in whichever database issued it; hosts have few endpoints, and
        // one without a store costs nothing.
        private async Task<HostedUpload?> FindUploadAsync(string secret, CancellationToken cancellationToken)
        {
            Exception? failed = null;
            foreach (var path in _endpoints.Paths)
            {
                try
                {
                    var (model, connFactory) = await LoadAsync(path);
                    if (await HostedUpload.FindAsync(model, connFactory, Storage, secret, _time.GetUtcNow(), cancellationToken) is { } upload)
                        return upload;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Endpoint {Endpoint} could not be asked for an upload.", path);
                    failed = ex;
                }
            }
            // Not a 404: the upload may be the one that could not be looked up.
            return failed is null ? null : throw new InvalidOperationException("An endpoint could not be asked for an upload.", failed);
        }

        private async Task<(IDbModel, IDbConnFactory)> LoadAsync(string path)
        {
            var inputs = await _endpoints.GetValueAsync(path);
            return (IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", path),
                IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", path));
        }

        private async Task ServeAsync(HttpContext context, CancellationToken cancellationToken)
        {
            var file = _routes.Open(context.Request.Query[DirectTransferRoutes.SealParameter]);
            var endpoint = file is null ? null : file.Endpoint ?? (_endpoints.Paths is [var only] ? only : null);
            if (file is null || endpoint is null || !_endpoints.HasPath(endpoint))
            {
                await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                return;
            }
            var (model, _) = await LoadAsync(endpoint);
            if (DirectUploads.FindColumn(model, file.Table, file.Column) is not var (table, column)
                || Storage.GetBucketConfig(table, column, model) is not { } bucket
                || Storage.ProviderFor(bucket) is not IHostedTransferProvider provider
                || await provider.StatAsync(bucket, file.FileKey, cancellationToken) is not { } stored)
            {
                await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                return;
            }

            var response = context.Response;
            var (disposition, contentType, inline) = FilePresentation.For(file.ContentType, file.Name, file.Inline);
            response.ContentType = contentType;
            response.Headers.ContentDisposition = disposition;
            response.Headers.AcceptRanges = "bytes";
            // A PDF viewer needs its own scripts and styles; nothing else shown here needs any.
            if (!(inline && contentType == "application/pdf"))
                response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";

            var (start, length, satisfiable, partial) =
                BifrostBlobMiddleware.ResolveRange(context.Request.Headers.Range.ToString(), stored.Size);
            if (!satisfiable)
            {
                response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                response.Headers.ContentRange = $"bytes */{stored.Size}";
                return;
            }
            if (partial)
            {
                response.StatusCode = StatusCodes.Status206PartialContent;
                response.Headers.ContentRange = $"bytes {start}-{start + length - 1}/{stored.Size}";
            }
            response.ContentLength = length;
            if (HttpMethods.IsHead(context.Request.Method))
                return;
            await Storage.CopyRangeToAsync(
                table, column, model, new FileMetadata { FileKey = file.FileKey }, response.Body, start, length, cancellationToken);
        }

        private static async Task AnswerAsync(HttpContext context, HttpStatusCode status, string message)
        {
            var response = context.Response;
            if (response.HasStarted)
            {
                // Part of the file is out already; cutting the connection is the only way to say so.
                context.Abort();
                return;
            }
            response.StatusCode = (int)status;
            response.ContentLength = null;
            response.ContentType = "text/plain; charset=utf-8";
            response.Headers.Remove("Content-Disposition");
            await response.WriteAsync(message, context.RequestAborted);
        }
    }
}
