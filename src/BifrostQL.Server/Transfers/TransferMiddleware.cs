using System.Collections.Concurrent;
using System.Net;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.Transfers;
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
    /// <param name="MaxUploadsPerCaller">Uploads at once to the targets one caller asked for.</param>
    /// <param name="MaxDownloadsPerCaller">Downloads at once from the addresses one caller with a user id asked for.</param>
    /// <param name="Deadline">How long one request may take from its first byte to its last.</param>
    /// <param name="Lookup">
    /// How long one endpoint may take to say whether an upload is its own. Anyone can send an address
    /// that looks right, and while an endpoint hangs each of them holds a slot for this long.
    /// </param>
    internal sealed record TransferLimits(
        int MaxUploads, int MaxDownloads, int MaxUploadsPerCaller, int MaxDownloadsPerCaller, TimeSpan Deadline, TimeSpan Lookup)
    {
        public static readonly TransferLimits Default = new(
            MaxUploads: 32, MaxDownloads: 64, MaxUploadsPerCaller: 8, MaxDownloadsPerCaller: 32,
            Deadline: TimeSpan.FromMinutes(10), Lookup: TimeSpan.FromSeconds(5));
    }

    /// <summary>How many of something each key may hold at once; keys that hold nothing take no room.</summary>
    internal sealed class Shares<TKey>(int max) where TKey : notnull
    {
        private readonly ConcurrentDictionary<TKey, int> _held = new();

        /// <summary>One more for <paramref name="key"/> until it is disposed, or null when it holds all it may.</summary>
        public IDisposable? TryTake(TKey key)
        {
            while (true)
            {
                var held = _held.GetOrAdd(key, 0);
                if (held >= max)
                    return null;
                if (_held.TryUpdate(key, held + 1, held))
                    return new Share(this, key);
            }
        }

        private void Return(TKey key)
        {
            while (true)
            {
                var held = _held[key];
                if (held == 1 ? _held.TryRemove(new KeyValuePair<TKey, int>(key, 1)) : _held.TryUpdate(key, held - 1, held))
                    return;
            }
        }

        private sealed class Share(Shares<TKey> shares, TKey key) : IDisposable
        {
            public void Dispose() => shares.Return(key);
        }
    }

    /// <summary>
    /// The two routes every file goes through but an <c>upload:presigned</c> column's:
    /// <c>PUT /_upload/&lt;secret&gt;</c> takes one file, <c>GET /_blob?s=&lt;seal&gt;</c> serves one. Neither takes a session: the address is the permission, given to a caller whose
    /// own was checked. They sit ahead of the login gate for that reason, and answer an address that
    /// opens nothing with one 404, whatever the reason. Only a good address is told more: that a body
    /// is the wrong size or type, or its file here already.
    ///
    /// <para>A request takes a slot before any lookup and is cut off at a deadline. Once the address is
    /// known, the caller it was made for has a share of the slots below the whole, and one upload runs
    /// at most once at a time, so slow requests with one caller's addresses leave room for the rest.
    /// An upload may send exactly the bytes that were declared for it, counted as they arrive.</para>
    /// </summary>
    internal sealed class TransferMiddleware
    {
        private sealed class Slots(int max) : ProtocolConnectionLimiter(max);

        private readonly FileStorageService _storage = new();

        private readonly RequestDelegate _next;
        private readonly PathCache<Inputs> _endpoints;
        private readonly TransferRoutes _routes;
        private readonly TimeProvider _time;
        private readonly TransferLimits _limits;
        private readonly ILogger<TransferMiddleware> _logger;
        private readonly Slots _uploads;
        private readonly Slots _downloads;
        private readonly Shares<string> _running = new(1);
        // The endpoints that did not answer when last asked for an upload.
        private readonly ConcurrentDictionary<string, bool> _unreachable = new(StringComparer.Ordinal);
        private readonly Shares<UploadOwner> _uploaders;
        private readonly Shares<UploadOwner> _downloaders;

        public TransferMiddleware(
            RequestDelegate next, PathCache<Inputs> endpoints, TransferRoutes routes,
            TransferLimits limits, ILogger<TransferMiddleware> logger, TimeProvider? time = null)
        {
            // Here, when the host starts: a limit of nothing would refuse every transfer as "busy".
            foreach (var most in new[] { limits.MaxUploads, limits.MaxDownloads, limits.MaxUploadsPerCaller, limits.MaxDownloadsPerCaller })
                ArgumentOutOfRangeException.ThrowIfLessThan(most, 1, nameof(limits));
            foreach (var longest in new[] { limits.Deadline, limits.Lookup })
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(longest, TimeSpan.Zero, nameof(limits));
            _next = next;
            _endpoints = endpoints;
            _routes = routes;
            _time = time ?? TimeProvider.System;
            _limits = limits;
            _logger = logger;
            _uploads = new Slots(limits.MaxUploads);
            _downloads = new Slots(limits.MaxDownloads);
            _uploaders = new Shares<UploadOwner>(limits.MaxUploadsPerCaller);
            _downloaders = new Shares<UploadOwner>(limits.MaxDownloadsPerCaller);
        }

        /// <summary>Mounts both routes when the host registered them (<c>AddBifrostQL</c>, <c>AddBifrostEndpoints</c>).</summary>
        public static void Map(IApplicationBuilder app)
        {
            if (app.ApplicationServices.GetService<TransferRoutes>() is null)
                return;
            app.UseMiddleware<TransferMiddleware>();
        }

        public Task InvokeAsync(HttpContext context)
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments(TransferRoutes.UploadPath, StringComparison.Ordinal, out var secret))
                return RunAsync(context, _uploads, "PUT", token => ReceiveAsync(context, secret.Value, token));
            // A blob address with no seal is a row's (BifrostBlobMiddleware), which has a session.
            if (path.Equals(TransferRoutes.DownloadPath, StringComparison.Ordinal)
                && context.Request.Query.ContainsKey(TransferRoutes.SealParameter))
                return RunAsync(context, _downloads, "GET, HEAD", async token =>
                {
                    try
                    {
                        await ServeAsync(context, token);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // Removed since it was looked at, as when its row was given another file.
                        await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                    }
                });
            // The GraphQL endpoint is a branch, whose path base holds its own path too; an address made
            // in it starts with the base these routes are mounted under.
            context.Items[TransferRoutes.PathBaseItemKey] = context.Request.PathBase.Value;
            return _next(context);
        }

        private async Task RunAsync(HttpContext context, Slots slots, string methods, Func<CancellationToken, Task> run)
        {
            var response = context.Response;
            response.Headers.CacheControl = "private, no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                // The same for every address. The headers that let another origin in are the host's own
                // UseCors, which answers a preflight before this when it is mounted first.
                response.Headers.Allow = $"{methods}, OPTIONS";
                response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            if (!methods.Split(", ").Contains(context.Request.Method, StringComparer.OrdinalIgnoreCase))
            {
                await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                return;
            }
            if (!slots.TryAcquire())
            {
                await RefuseBusyAsync(context);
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
                    var error = BifrostErrorSink.ServerFault("The transfer failed.", "A file transfer faulted.",
                        $"{nameof(TransferMiddleware)}.{nameof(InvokeAsync)}", ex);
                    await AnswerAsync(context, HttpStatusCode.InternalServerError, error.Message);
                }
            }
            finally
            {
                slots.Release();
            }
        }

        private const string NotFound = "Not found.";

        private static Task RefuseBusyAsync(HttpContext context)
        {
            context.Response.Headers.RetryAfter = "5";
            return AnswerAsync(context, HttpStatusCode.ServiceUnavailable, "Too many transfers are running. Try again in a moment.");
        }

        private async Task ReceiveAsync(HttpContext context, string? path, CancellationToken cancellationToken)
        {
            var secret = path is { Length: > 1 } ? path[1..] : null;
            var (upload, allAsked) = UploadToken.IsWellFormed(secret) ? await FindUploadAsync(secret!, cancellationToken) : (null, true);
            if (upload is null && !allAsked)
            {
                // Not a 404: the upload may be the one that could not be looked up.
                context.Response.Headers.RetryAfter = "5";
                await AnswerAsync(context, HttpStatusCode.ServiceUnavailable, "The upload could not be looked up. Try again in a moment.");
                return;
            }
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
                await RefuseSizeAsync(context);
                return;
            }
            using var running = _running.TryTake(upload.Id);
            if (running is null)
            {
                await AnswerAsync(context, HttpStatusCode.Conflict, "This file is being sent already.");
                return;
            }
            using var share = _uploaders.TryTake(upload.Owner);
            if (share is null)
            {
                await RefuseBusyAsync(context);
                return;
            }
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = upload.Size + 1;
            switch (await upload.ReceiveAsync(request.Body, cancellationToken))
            {
                case ReceiveOutcome.Stored:
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                case ReceiveOutcome.AlreadyStored:
                    // What S3 answers a signed If-None-Match. Not a success: whoever sent the first file,
                    // it need not be the one this request holds.
                    await AnswerAsync(context, HttpStatusCode.PreconditionFailed,
                        "A file was received at this address already. Ask for a new upload target to send another.");
                    return;
                default:
                    await RefuseSizeAsync(context);
                    return;
            }
        }

        // Does not say which size: the address alone would then be enough to make a file that fits.
        private static Task RefuseSizeAsync(HttpContext context)
            => AnswerAsync(context, HttpStatusCode.BadRequest, "The body is not the size the upload target was asked for.");

        // The secret names its record in whichever database issued it; hosts have few endpoints, and
        // one without a store costs nothing. The loaded ones come first, so an upload of theirs does not
        // wait for one that is still loading. AllAsked is false when an endpoint could not answer in time.
        private async Task<(HostedUpload? Upload, bool AllAsked)> FindUploadAsync(string secret, CancellationToken cancellationToken)
        {
            var allAsked = true;
            foreach (var path in _endpoints.Paths.OrderByDescending(p => _endpoints.TryGetLoaded(p, out _)))
            {
                try
                {
                    using var limit = new CancellationTokenSource(_limits.Lookup, _time);
                    using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
                    var (model, connFactory) = await LoadAsync(path, either.Token);
                    var upload = await HostedUpload.FindAsync(model, connFactory, _storage, secret, _time.GetUtcNow(), either.Token);
                    if (_unreachable.TryRemove(path, out _))
                        _logger.LogInformation("Endpoint {Endpoint} can be asked for uploads again.", path);
                    if (upload is not null)
                        return (upload, true);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    allAsked = false;
                    // Anyone can send such a request, so the log gets a line when an endpoint stops
                    // answering and not one for each.
                    _logger.Log(_unreachable.TryAdd(path, true) ? LogLevel.Warning : LogLevel.Debug, ex,
                        "Endpoint {Endpoint} could not be asked for an upload.", path);
                }
            }
            return (null, allAsked);
        }

        // The load is every caller's: this one stops waiting for it, and it goes on.
        private async Task<(IDbModel, IDbConnFactory)> LoadAsync(string path, CancellationToken cancellationToken)
        {
            var inputs = await _endpoints.GetValueAsync(path).WaitAsync(cancellationToken);
            return (IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", path),
                IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", path));
        }

        private async Task ServeAsync(HttpContext context, CancellationToken cancellationToken)
        {
            var file = _routes.Open(context.Request.Query[TransferRoutes.SealParameter]);
            var endpoint = file is null ? null : file.Endpoint ?? (_endpoints.Paths is [var only] ? only : null);
            if (file is null || endpoint is null || !_endpoints.HasPath(endpoint))
            {
                await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                return;
            }
            using var share = file.Caller is { } caller ? _downloaders.TryTake(caller) : null;
            if (file.Caller is not null && share is null)
            {
                await RefuseBusyAsync(context);
                return;
            }
            var (model, _) = await LoadAsync(endpoint, cancellationToken);
            if (TokenUploads.FindColumn(model, file.Table, file.Column) is not var (table, column)
                || model.HiddenTables.Contains(table)
                || !_storage.IsFileStorageColumn(table, column, model)
                || FileTransfers.Of(_storage, table, column, model) is not { Hosted: { } provider } transfers
                || await provider.StatAsync(transfers.Bucket, file.FileKey, cancellationToken) is not { } stored)
            {
                await AnswerAsync(context, HttpStatusCode.NotFound, NotFound);
                return;
            }

            var response = context.Response;
            var pointer = new FileMetadata { FileKey = file.FileKey };
            var (disposition, contentType, inline) = FilePresentation.For(file.ContentType, file.Name, file.Inline);
            if (inline)
            {
                // The type is the uploader's word. As on the row's own route, only bytes that are what
                // they claim are shown in place.
                using var head = new MemoryStream();
                await _storage.CopyRangeToAsync(table, column, model, pointer, head, 0, Math.Min(stored.Size, SniffedBytes), cancellationToken);
                if (BifrostBlobMiddleware.Sniff(head.ToArray()).Mime != contentType)
                    (disposition, contentType, inline) = FilePresentation.For(null, file.Name, false);
            }
            response.ContentType = contentType;
            response.Headers.ContentDisposition = disposition;
            response.Headers.AcceptRanges = "bytes";
            // Browsers refuse to open their PDF viewer in a sandboxed document, so an inline PDF goes
            // without one. It is no document of this origin: the bytes start as a PDF, the type is
            // application/pdf and sniffing is off, and the viewer runs a PDF's scripts in its own origin.
            response.Headers.ContentSecurityPolicy = inline && contentType == "application/pdf"
                ? "base-uri 'none'; form-action 'none'"
                : "default-src 'none'; sandbox";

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
            await _storage.CopyRangeToAsync(
                table, column, model, pointer, response.Body, start, length, cancellationToken);
        }

        private const int SniffedBytes = 16;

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
            foreach (var ofTheFile in new[] { "Content-Disposition", "Content-Range", "Accept-Ranges" })
                response.Headers.Remove(ofTheFile);
            await response.WriteAsync(message, context.RequestAborted);
        }
    }
}
