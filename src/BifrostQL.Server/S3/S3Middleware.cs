using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.Transfers;
using BifrostQL.Core.Utils;
using BifrostQL.Server.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace BifrostQL.Server.S3
{
    /// <summary>
    /// The opt-in S3-compatible HTTP front door. Enforces request size limits before any
    /// buffering, authenticates the request via <see cref="S3SigV4Verifier"/> (SigV4 header or
    /// presigned GET), and maps every failure to a deterministic S3 XML error envelope.
    ///
    /// <para>This slice is routing + auth + errors only: GetObject/PutObject data operations
    /// are deferred to later slices, so an authenticated data request answers
    /// <c>501 NotImplemented</c>. Auth is still fully enforced first, so the negative-path
    /// contract (bad signature, expired/skewed date, excessive expiry, missing/altered signed
    /// material, unknown/disabled key) is exercised without any data path existing yet.</para>
    ///
    /// <para>Only <see cref="S3ProtocolException"/> — a deliberately user-facing type with a
    /// curated message — is mapped onto the wire verbatim; every other exception maps to a
    /// generic sanitized InternalError with detail logged server-side only
    /// (.claude/rules/protocol-adapter-security.md invariants 1 and 3).</para>
    ///
    /// <para><b>One error funnel, no per-op-class catches</b> (invariant 10). Every op class —
    /// ListBuckets, ListObjectsV2, GetObject/HeadObject, PutObject, CopyObject (source AND
    /// destination) — routes its denial/addressing failures to the single try/catch in
    /// <see cref="InvokeAsync"/>. Divergence between siblings is therefore impossible by
    /// construction, rather than kept in sync by review: this seam drifted twice under the
    /// per-op-class scheme, most recently with ListObjectsV2 answering <c>500</c> where every
    /// sibling answered a non-enumerating <c>404</c> — a readable existence/authorization
    /// oracle. DeleteObject is the sole local catch and is an op-class OUTCOME (idempotent 204
    /// for a target the caller cannot see), not an error mapping.</para>
    ///
    /// <para>The funnel maps by condition code: <c>NOT_FOUND</c> and <c>ACCESS_DENIED</c> answer
    /// the non-enumerating 404, <c>CONFLICT</c> and <c>EXCLUSION_VIOLATION</c> answer 409, and
    /// every other exception is a fault: 500 with the detail logged at Error.</para>
    /// </summary>
    public sealed class S3Middleware
    {
        private readonly RequestDelegate _next;
        private readonly S3Options _options;
        private readonly S3SigV4Verifier _verifier;
        private readonly S3Listing _listing;
        private readonly FileObjectSeam _seam;
        private readonly ILogger<S3Middleware> _logger;

        public S3Middleware(
            RequestDelegate next,
            S3Options options,
            S3SigV4Verifier verifier,
            S3Listing listing,
            FileObjectSeam seam,
            ILogger<S3Middleware> logger)
        {
            _next = next ?? throw new ArgumentNullException(nameof(next));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
            _listing = listing ?? throw new ArgumentNullException(nameof(listing));
            _seam = seam ?? throw new ArgumentNullException(nameof(seam));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var requestId = S3XmlError.NewRequestId();
            try
            {
                EnforceLimits(context.Request);
                RaiseServerBodyLimit(context);

                // Cancellation is honored before any auth work so a client abort short-circuits
                // the HMAC/PBKDF2 cost.
                context.RequestAborted.ThrowIfCancellationRequested();

                var userContext = await _verifier.VerifyAsync(context.Request, context.RequestAborted);

                await DispatchAsync(context, userContext, requestId);
            }
            catch (S3ProtocolException ex)
            {
                await WriteErrorAsync(context, ex.HttpStatus, ex.Code, ex.Message, requestId);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // Client went away; nothing to write.
            }
            catch (FileObjectResidueException ex)
            {
                // Post-authorization internal failure that ORPHANED a blob (the pointer write
                // failed AND the compensating rollback failed too). The operator must reclaim the
                // orphan, so log at Error WITH the storage key — never Debug, which is invisible at
                // production levels. The wire gets a sanitized 500: the seam message embeds the
                // storage key and is not wire-safe (invariant 3). A not-found answer would be
                // wrong here — it would misreport a broken server as a missing object. This catch
                // MUST precede the one below: the type derives from BifrostExecutionError.
                _logger.LogError(
                    ex, "S3 {Method} {Path} left orphaned storage residue at key '{StorageKey}' (request {RequestId}).",
                    context.Request.Method, LoggedPath(context.Request), ex.StorageKey, requestId);
                var residueError = S3ProtocolException.InternalError();
                await WriteErrorAsync(context, residueError.HttpStatus, residueError.Code, residueError.Message, requestId);
            }
            catch (BifrostExecutionError ex) when (IsNotFoundCondition(ex))
            {
                // THE denial/addressing funnel — one catch for EVERY op class (invariant 10).
                // An addressing fault (unknown bucket, wrong key arity, non-file column), a row or
                // table the caller may not see (cross-tenant, scoped-away, table- or column-level
                // policy read-deny), or an unparseable stored pointer all arrive here, from the
                // read seam, the write seam, and the listing alike.
                //
                // It matches by CONDITION CODE, never by exception type. Matching on the type
                // (InvalidOperationException or BifrostExecutionError) folded an exhausted
                // connection pool, an ObjectDisposedException and a CONFLICT into the same 404,
                // so a broken server read as a missing object and the operator heard nothing
                // above Debug.
                //
                // Mapping them in ONE place is the point: the S3 epic previously kept N per-op-class
                // catches in sync by review, and they drifted twice — first on the read paths
                // (fixed in 82376b7), then on ListObjectsV2, which had no catch at all and answered
                // 500 where every sibling answered a clean 404. A caller could read the difference
                // as an existence/authorization oracle. With a single funnel there is no second
                // catch to drift.
                //
                // The answer is the addressed resource's own non-enumerating "not found" — NoSuchKey
                // for an object-level address, NoSuchBucket at bucket/service level — so the wire
                // stays valid S3 while carrying no information about which condition occurred.
                // Detail is logged server-side only (invariant 3).
                _logger.LogDebug(
                    ex, "S3 {Method} {Path} unaddressable, corrupt, or denied (request {RequestId}).",
                    context.Request.Method, LoggedPath(context.Request), requestId);
                var notFound = NotFoundForRequest(context.Request);
                await WriteErrorAsync(context, notFound.HttpStatus, notFound.Code, notFound.Message, requestId);
            }
            catch (BifrostExecutionError ex) when (IsConflictCondition(ex))
            {
                // The database refused the write because it conflicts with stored rows. The caller
                // can act on it, so it is a 409, not a fault and not a missing object. The wire
                // carries a fixed message; the constraint name and values stay in the log.
                _logger.LogInformation(
                    ex, "S3 {Method} {Path} refused as a conflict (request {RequestId}).",
                    context.Request.Method, LoggedPath(context.Request), requestId);
                var conflict = S3ProtocolException.Conflict();
                await WriteErrorAsync(context, conflict.HttpStatus, conflict.Code, conflict.Message, requestId);
            }
            catch (BifrostExecutionError ex) when (RefusedFile(ex) is not null)
            {
                // The column does not take this file. The caller can act on it, so it is a 400 and
                // not a fault an SDK retries. The wire carries fixed text; the column's rule stays in the
                // log, escaped because its message quotes the caller's Content-Type.
                _logger.LogInformation(
                    "S3 {Method} {Path} refused the file (request {RequestId}): {Reason}",
                    context.Request.Method, LoggedPath(context.Request), requestId, LogText.Escape(ex.Message));
                var refused = RefusedFile(ex)!;
                await WriteErrorAsync(context, refused.HttpStatus, refused.Code, refused.Message, requestId);
            }
            catch (Exception ex)
            {
                // Every other failure is a fault: a driver error, a disposed connection, an
                // exhausted pool, a storage outage. Never forward its message onto the wire
                // (invariant 3): log full detail at Error, return a generic sanitized envelope.
                _logger.LogError(
                    ex, "S3 {Method} {Path} failed (request {RequestId}).",
                    context.Request.Method, LoggedPath(context.Request), requestId);
                var internalError = S3ProtocolException.InternalError();
                await WriteErrorAsync(context, internalError.HttpStatus, internalError.Code, internalError.Message, requestId);
            }
        }

        /// <summary>
        /// The request path as it may appear in a log line: the escaped URI form, never the
        /// decoded <see cref="PathString.Value"/>. Kestrel decodes <c>%0D%0A</c> in a path to a
        /// real CR/LF, and the error funnel logs whatever path the caller sent, so the decoded form
        /// let a caller start a forged log line. The escaped form keeps the
        /// object key readable and puts control characters back as <c>%0D</c>/<c>%0A</c>.
        /// </summary>
        private static string LoggedPath(HttpRequest request) => request.Path.ToUriComponent();

        /// <summary>
        /// The non-enumerating "not found" for the resource a request addresses: an object-level
        /// path (bucket + key) answers <c>NoSuchKey</c>, a bucket- or service-level path answers
        /// <c>NoSuchBucket</c>. Keyed off the ADDRESS, never off the condition, so every condition
        /// reaching the funnel is indistinguishable within an op class, and the code an S3 client
        /// receives still matches the resource kind it asked for.
        /// </summary>
        /// <summary>
        /// The conditions that answer a non-enumerating "not found": an address naming nothing
        /// the caller can see (<see cref="BifrostExecutionError.NotFoundCode"/>, raised by the
        /// file-object seam) and a refusal from the authorization transformers
        /// (<see cref="BifrostExecutionError.AccessDeniedCode"/>, raised by the read pipeline the
        /// listing uses and by the write pipeline). Nothing else.
        /// </summary>
        private static bool IsNotFoundCondition(BifrostExecutionError ex)
            => ex.ErrorCode is BifrostExecutionError.NotFoundCode or BifrostExecutionError.AccessDeniedCode;

        /// <summary>A write refused because it conflicts with stored rows.</summary>
        private static bool IsConflictCondition(BifrostExecutionError ex)
            => ex.ErrorCode is BifrostExecutionError.ConflictCode or BifrostExecutionError.ExclusionViolationCode;

        /// <summary>The answer for a file the column or its bucket does not take, or null for any other error.</summary>
        private static S3ProtocolException? RefusedFile(BifrostExecutionError ex) => ex.ErrorCode switch
        {
            FileStorageErrors.FileTooLargeCode => S3ProtocolException.EntityTooLarge(),
            FileStorageErrors.ContentTypeRequiredCode or FileStorageErrors.ContentTypeNotAllowedCode
                => S3ProtocolException.InvalidArgument("The object's content type is not accepted here."),
            FileStorageErrors.UploadTokenRequiredCode
                => S3ProtocolException.InvalidRequest("Objects under this prefix cannot be written over S3."),
            _ => null,
        };

        private static S3ProtocolException NotFoundForRequest(HttpRequest request)
            => (request.Path.Value ?? string.Empty).Trim('/').Contains('/')
                ? S3ProtocolException.NoSuchKey()
                : S3ProtocolException.NoSuchBucket();

        /// <summary>
        /// Routes an authenticated request to the operation its path/method/query name.
        /// The service root and bucket level serve the list operations (GET only);
        /// an object-level path serves GetObject (GET), HeadObject (HEAD), and — when
        /// <see cref="S3Options.EnableWrites"/> is on — PutObject (PUT) and DeleteObject
        /// (DELETE). Every other authenticated request — bucket/service-level writes, the
        /// legacy ListObjects v1, multipart, and (when writes are off) every mutation — is a
        /// clean, authenticated 501.
        /// </summary>
        private async Task DispatchAsync(HttpContext context, IDictionary<string, object?> userContext, string requestId)
        {
            var request = context.Request;
            // Inside the mounted branch the path is the remainder after the S3 prefix:
            // "/" (or empty) is the service root, "/bucket" is a bucket, and anything
            // with a further segment addresses an object.
            var resource = (request.Path.Value ?? string.Empty).Trim('/');

            var isGet = HttpMethods.IsGet(request.Method);
            var isHead = HttpMethods.IsHead(request.Method);
            var isPut = HttpMethods.IsPut(request.Method);
            var isDelete = HttpMethods.IsDelete(request.Method);

            if (isPut || isDelete)
            {
                await DispatchWriteAsync(context, userContext, requestId, resource, isPut);
                return;
            }

            if (!isGet && !isHead)
                throw S3ProtocolException.NotImplemented();

            if (resource.Length == 0)
            {
                if (!isGet)
                    throw S3ProtocolException.NotImplemented();
                var buckets = await _listing.ListBucketsAsync(userContext, context.RequestAborted);
                var ownerId = OwnerId(userContext);
                await WriteXmlAsync(context, S3ListXml.ListAllMyBuckets(buckets, ownerId, ownerId), requestId);
                return;
            }

            var slash = resource.IndexOf('/');

            // Bucket-level: no object key (no further '/'). ListObjectsV2 only.
            if (slash < 0)
            {
                if (!isGet)
                    throw S3ProtocolException.NotImplemented();

                // ListObjectsV2 is selected by list-type=2; the legacy v1 listing is a non-goal.
                if (request.Query["list-type"].ToString() != "2")
                    throw S3ProtocolException.NotImplemented();

                var page = await _listing.ListObjectsV2Async(
                    bucket: resource,
                    prefix: NullIfEmpty(request.Query["prefix"].ToString()),
                    delimiter: NullIfEmpty(request.Query["delimiter"].ToString()),
                    maxKeys: ParseMaxKeys(request.Query["max-keys"].ToString()),
                    continuationToken: NullIfEmpty(request.Query["continuation-token"].ToString()),
                    startAfter: NullIfEmpty(request.Query["start-after"].ToString()),
                    userContext: userContext,
                    cancellationToken: context.RequestAborted);

                await WriteXmlAsync(context, S3ListXml.ListObjectsV2(page), requestId);
                return;
            }

            RefuseObjectSubresource(request);

            // Object-level: GetObject (GET) / HeadObject (HEAD).
            await GetOrHeadObjectAsync(
                context, userContext, requestId,
                bucket: resource[..slash], key: resource[(slash + 1)..], headOnly: isHead);
        }

        /// <summary>
        /// Refuses a request whose query addresses something other than the object itself: a
        /// sub-resource (<c>?tagging</c>, <c>?acl</c>), a part of a multipart upload, a version.
        /// S3 selects those operations by query parameter on the object's own path and method, so
        /// only parameters known to leave the operation alone pass; any other answers 501.
        /// </summary>
        private static void RefuseObjectSubresource(HttpRequest request)
        {
            foreach (var name in request.Query.Keys)
            {
                var leavesOperationAlone =
                    name.Equals("x-id", StringComparison.OrdinalIgnoreCase)                   // the operation name an SDK adds
                    || name.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase)          // presigning
                    || name.StartsWith("response-", StringComparison.OrdinalIgnoreCase)       // response header overrides: Disposition honours one
                    || AsksForTheOnlyPart(request, name);
                if (!leavesOperationAlone)
                    throw S3ProtocolException.NotImplemented();
            }
        }

        /// <summary>
        /// Whether the query asks to read part 1. Every object here has one part, so that is the
        /// object itself, and the AWS SDKs' transfer managers open an ordinary download with it.
        /// </summary>
        private static bool AsksForTheOnlyPart(HttpRequest request, string name)
            => name.Equals("partNumber", StringComparison.OrdinalIgnoreCase)
                && request.Query[name] == "1"
                && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method));

        /// <summary>
        /// Serves GetObject/HeadObject through the authorized <see cref="FileObjectSeam"/>:
        /// the row is resolved under the caller's identity FIRST, so a missing,
        /// unauthorized, or object-less row is indistinguishable from a bad address —
        /// all answer <c>NoSuchKey</c>, never confirming existence (non-enumerating).
        /// Conditional headers (RFC 7232) are applied before any range handling; a
        /// single satisfiable range is streamed as 206, an unsatisfiable one is 416,
        /// and anything else is the whole object — always streamed, never buffered.
        /// HEAD returns the identical headers with no body.
        /// </summary>
        private async Task GetOrHeadObjectAsync(
            HttpContext context, IDictionary<string, object?> userContext, string requestId,
            string bucket, string key, bool headOnly)
        {
            // Addressing faults, corrupt pointers and policy read-denies propagate to the
            // request-dispatch funnel in InvokeAsync, which maps them for EVERY op class alike.
            var resolved = await _seam.ResolveAsync(bucket, key, userContext, context.RequestAborted);

            // A row that does not exist, is not visible to this caller, or holds no
            // object: one answer for all three (non-enumerating error policy).
            if (resolved is null)
                throw S3ProtocolException.NoSuchKey();

            var request = context.Request;

            // Conditional preconditions take effect before range handling.
            var precondition = S3ConditionalRequest.Evaluate(
                ifMatch: NullIfEmpty(request.Headers.IfMatch.ToString()),
                ifNoneMatch: NullIfEmpty(request.Headers.IfNoneMatch.ToString()),
                ifModifiedSince: NullIfEmpty(request.Headers.IfModifiedSince.ToString()),
                ifUnmodifiedSince: NullIfEmpty(request.Headers.IfUnmodifiedSince.ToString()),
                etag: resolved.ETag,
                lastModified: resolved.LastModified);

            if (precondition == S3PreconditionOutcome.PreconditionFailed)
                throw S3ProtocolException.PreconditionFailed();
            if (precondition == S3PreconditionOutcome.NotModified)
            {
                WriteNotModified(context, resolved, requestId);
                return;
            }

            var length = resolved.ContentLength;
            var range = S3RangeParser.Parse(NullIfEmpty(request.Headers.Range.ToString()), length);
            if (range.Kind == S3RangeKind.Unsatisfiable)
            {
                await WriteRangeNotSatisfiableAsync(context, length, requestId);
                return;
            }

            var partial = range.Kind == S3RangeKind.Satisfiable;
            var start = partial ? range.Start : 0;
            var count = partial ? range.Length : length;

            WriteObjectHeaders(context, resolved, requestId, start, count, length, partial);
            context.Response.StatusCode = partial ? 206 : 200;

            // HEAD carries the same headers with no body.
            if (headOnly)
                return;

            await _seam.CopyContentToAsync(resolved, context.Response.Body, start, count, context.RequestAborted);
        }

        /// <summary>
        /// Routes a write verb (PUT/DELETE). The write gate is the FIRST thing checked —
        /// before the body is read, the address is parsed, or any mutation intent is built —
        /// so a disabled write surface does nothing at all and cannot be probed for behaviour
        /// (fail-closed by construction; .claude/rules/protocol-adapter-security.md invariant 7).
        /// Only object-level writes are served; bucket/service-level writes (CreateBucket,
        /// DeleteBucket) are a non-goal and answer 501.
        /// </summary>
        private async Task DispatchWriteAsync(
            HttpContext context, IDictionary<string, object?> userContext, string requestId,
            string resource, bool isPut)
        {
            // GATE — off by default. No body read, no address parse, no intent.
            if (!_options.EnableWrites)
                throw S3ProtocolException.NotImplemented();

            var slash = resource.IndexOf('/');
            if (slash < 0)
                // A write with no object key addresses a bucket/the service; not a goal.
                throw S3ProtocolException.NotImplemented();

            RefuseObjectSubresource(context.Request);

            var bucket = resource[..slash];
            var key = resource[(slash + 1)..];

            if (isPut)
            {
                // A PUT carrying x-amz-copy-source is CopyObject (server-side copy), not a
                // body upload; it is dispatched separately so the source is read through the
                // authorized read seam before the destination is written.
                if (context.Request.Headers.ContainsKey("x-amz-copy-source"))
                    await CopyObjectAsync(context, userContext, requestId, bucket, key);
                else
                    await PutObjectAsync(context, userContext, requestId, bucket, key);
            }
            else
                await DeleteObjectAsync(context, userContext, requestId, bucket, key);
        }

        /// <summary>
        /// Serves PutObject: validates the payload (length, single-part SHA-256, user-metadata
        /// limits), then writes through the authorized <see cref="FileObjectSeam"/> — hence the
        /// full mutation pipeline (tenant scoping, audit, soft-delete, encryption-on-write,
        /// CDC/history), with the seam supplying only the positional PK and the caller's
        /// identity and building no predicate of its own. The body is bounded to
        /// <see cref="S3Options.MaxBodyBytes"/> as it is read, so an undeclared or lying
        /// Content-Length cannot make the endpoint buffer without limit.
        ///
        /// <para>Chunked/streaming SigV4, multipart, and server-side copy are non-goals and
        /// answer 501. A row the caller cannot see or write is indistinguishable from a missing
        /// key (NoSuchKey), so a cross-tenant or forged address is a non-enumerating 404 and
        /// never reaches the storage provider — the seam vetoes before any blob is touched.</para>
        /// </summary>
        private async Task PutObjectAsync(
            HttpContext context, IDictionary<string, object?> userContext, string requestId,
            string bucket, string key)
        {
            var request = context.Request;

            // Non-goals rejected before the body is read.
            var declaredHash = request.Headers["x-amz-content-sha256"].ToString();
            if (declaredHash.StartsWith("STREAMING-", StringComparison.OrdinalIgnoreCase))
                throw S3ProtocolException.NotImplemented("Chunked/streaming uploads are not supported.");

            // A non-chunked PutObject must declare its length; without it there is no
            // completeness check and no signed-length invariant to hold to.
            if (request.ContentLength is not { } declaredLength)
                throw S3ProtocolException.MissingContentLength();

            var contentType = NullIfEmpty(request.Headers.ContentType.ToString());
            var customMetadata = ReadUserMetadata(request);

            var content = await ReadBoundedBodyAsync(request.Body, context.RequestAborted);

            // The bytes actually received must match the declared (and signed) length: a
            // truncated or over-long body is an IncompleteBody, never a silently stored
            // partial object.
            if (content.LongLength != declaredLength)
                throw S3ProtocolException.IncompleteBody();

            // Single-part integrity: when the client declares a concrete payload hash it must
            // match the bytes. UNSIGNED-PAYLOAD opts out of the check (the signature still
            // authenticated the request); a streaming marker was already rejected above.
            if (!string.IsNullOrEmpty(declaredHash)
                && !declaredHash.Equals(S3SigV4.UnsignedPayload, StringComparison.OrdinalIgnoreCase))
            {
                var actualHash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
                if (!actualHash.Equals(declaredHash, StringComparison.OrdinalIgnoreCase))
                    throw S3ProtocolException.ContentSha256Mismatch();
            }

            // Denial/unaddressable/corrupt-pointer (→ one non-enumerating 404) and orphaned
            // storage residue (→ sanitized 500) are both mapped by the funnel in InvokeAsync.
            // Critically, on a denial the pipeline vetoed before the provider was ever asked to
            // store anything (invariant 8a).
            var resolved = await _seam.PutAsync(
                bucket, key, content, contentType, customMetadata, userContext, context.RequestAborted);

            var response = context.Response;
            response.StatusCode = 200;
            response.Headers["x-amz-request-id"] = requestId;
            // The ETag is the single-part rule: the MD5 the pipeline persisted at write time,
            // read straight back from the stored object rather than recomputed.
            if (!string.IsNullOrEmpty(resolved.ETag))
                response.Headers.ETag = $"\"{resolved.ETag}\"";
            response.ContentLength = 0;
        }

        /// <summary>
        /// Serves CopyObject (same-service): reads the source through the authorized read
        /// seam and writes the destination through the full put/mutation path, with the two
        /// authorizations independent and BOTH required before any destination write.
        ///
        /// <para>Order is deliberate. The source is resolved FIRST under the caller's identity
        /// (<see cref="FileObjectSeam.ResolveAsync"/>) — a source the caller cannot see,
        /// that does not exist, or that holds no object is a single non-enumerating
        /// <c>NoSuchKey</c>, exactly as GetObject answers, and the destination is never
        /// touched. Only once the source read has passed is the destination written via
        /// <see cref="FileObjectSeam.PutAsync"/>, which runs the destination's OWN
        /// tenant/permission gate and the full mutation pipeline, stores the bytes on a fresh
        /// random storage key, and compensates on veto (invariant 8a) — so a caller who can
        /// read the source but not write the destination (or vice versa) copies nothing.</para>
        ///
        /// <para>Metadata directive: <c>COPY</c> (default) inherits the source's content type
        /// and user metadata; <c>REPLACE</c> takes them from this request. A self-copy
        /// (source == destination) is only legal under <c>REPLACE</c> — a <c>COPY</c>
        /// self-copy is the S3 <c>InvalidRequest</c> no-op. Multipart copy, versioned
        /// sources, and cross-deployment/external URLs are non-goals.</para>
        /// </summary>
        private async Task CopyObjectAsync(
            HttpContext context, IDictionary<string, object?> userContext, string requestId,
            string destBucket, string destKey)
        {
            var request = context.Request;

            var (srcBucket, srcKey) = S3CopySource.Parse(request.Headers["x-amz-copy-source"].ToString());

            // --- source-read authorization (independent of the destination) ---
            // Resolve the source under the caller's identity through the authorized read seam
            // FIRST, and fully, before the destination is touched at all. A missing,
            // unauthorized (cross-tenant), or object-less source is one non-enumerating
            // NoSuchKey — the same answer GetObject gives, so the copy is not an existence
            // oracle for objects the caller cannot read.
            // A source addressing fault, corrupt pointer, or policy read-deny is the same failure
            // family GetObject raises, and reaches the same funnel — so a copy is not an
            // existence/authorization oracle for a source the caller cannot read.
            var source = await _seam.ResolveAsync(srcBucket, srcKey, userContext, context.RequestAborted)
                ?? throw S3ProtocolException.NoSuchKey();

            // The source is materialized in memory before being handed to the destination
            // write, so an object larger than the body cap is rejected rather than buffered.
            if (source.ContentLength > _options.MaxBodyBytes)
                throw S3ProtocolException.EntityTooLarge();

            // Metadata directive: COPY (default) inherits from the source; REPLACE takes the
            // content type and user metadata from this request. An unknown value is a client error.
            var directive = NullIfEmpty(request.Headers["x-amz-metadata-directive"].ToString());
            bool replace;
            if (directive is null || directive.Equals("COPY", StringComparison.OrdinalIgnoreCase))
                replace = false;
            else if (directive.Equals("REPLACE", StringComparison.OrdinalIgnoreCase))
                replace = true;
            else
                throw S3ProtocolException.InvalidArgument("x-amz-metadata-directive must be COPY or REPLACE.");

            // Self-copy is only legal when it changes metadata (REPLACE). A COPY self-copy is
            // a no-op S3 rejects as InvalidRequest.
            if (!replace && string.Equals(srcBucket, destBucket, StringComparison.Ordinal)
                && string.Equals(srcKey, destKey, StringComparison.Ordinal))
                throw S3ProtocolException.InvalidRequest(
                    "This copy request is illegal because it is trying to copy an object to itself " +
                    "without changing the object's metadata.");

            var contentType = replace ? NullIfEmpty(request.Headers.ContentType.ToString()) : source.ContentType;
            IReadOnlyDictionary<string, string>? customMetadata = replace
                ? ReadUserMetadata(request)
                : source.CustomMetadata.Count == 0 ? null : source.CustomMetadata;

            var content = await _seam.GetContentAsync(source, context.RequestAborted);

            // --- destination-write authorization + write ---
            // PutAsync applies the destination's own tenant/permission gate and the full
            // mutation pipeline, writes the bytes to a FRESH random storage key, compensates
            // on veto (invariant 8a), and detects a scoped-away write via AffectedRows (8b).
            // Source read has already passed, so BOTH checks hold before the destination
            // pointer commits.
            // Destination denial/unaddressable/scoped-away and orphaned residue are mapped by the
            // funnel, exactly as for PutObject; on a denial the pipeline vetoed before the
            // provider stored the destination pointer (invariant 8a).
            var stored = await _seam.PutAsync(
                destBucket, destKey, content, contentType, customMetadata, userContext, context.RequestAborted);

            var response = context.Response;
            response.StatusCode = 200;
            response.ContentType = "application/xml";
            response.Headers["x-amz-request-id"] = requestId;
            // The ETag lives in the CopyObjectResult body (not a response header), matching S3:
            // it is the destination's newly persisted single-part MD5, read back from the store.
            await response.WriteAsync(
                S3ListXml.CopyObjectResult(stored.ETag, stored.LastModified), context.RequestAborted);
        }

        /// <summary>
        /// Serves DeleteObject: routes the removal through the authorized seam (which clears
        /// the row's file pointer via the mutation pipeline first, then reclaims the blob —
        /// never a direct provider delete, never a predicate built here). S3 delete is
        /// idempotent, so a missing object, a cross-tenant/forged address (vetoed by the
        /// pipeline before the provider is touched), or a malformed key all answer the same
        /// 204 No Content — non-enumerating, and destroying nothing the caller was not
        /// authorized to remove. 204 means the object is gone for this caller: a cleared pointer
        /// (the write affected a row) or a target the caller cannot see. A visible object whose
        /// pointer write was refused or affected zero rows answers 404, a conflict 409, a fault 500.
        /// </summary>
        private async Task DeleteObjectAsync(
            HttpContext context, IDictionary<string, object?> userContext, string requestId,
            string bucket, string key)
        {
            try
            {
                await _seam.DeleteAsync(bucket, key, userContext, context.RequestAborted);
            }
            catch (FileObjectResidueException ex)
            {
                // The pointer was cleared (committed) but the blob delete then failed: the object is
                // now unreferenced residue an operator must reclaim. DELETE is idempotent, so the
                // wire still answers 204 — but the orphan is NOT swallowed at Debug: log it at Error
                // WITH the storage key so it can be found and collected.
                _logger.LogError(
                    ex, "DeleteObject left orphaned storage residue at key '{StorageKey}' (request {RequestId}).",
                    ex.StorageKey, requestId);
            }
            catch (BifrostExecutionError ex) when (ex.ErrorCode == BifrostExecutionError.NotFoundCode)
            {
                // The ONE op class that keeps a local catch, and deliberately: S3 delete is
                // idempotent, so its answer to a target the caller cannot see (unaddressable,
                // missing, cross-tenant, read-denied) is 204 — the object is absent from where
                // the caller stands, and a missing row answers the same, so this is no oracle.
                // It is an op-class OUTCOME the protocol defines, not an error MAPPING, and it
                // produces no error envelope, so it cannot drift from the funnel.
                //
                // It matches NotFoundCode only. A visible row whose pointer write was refused or
                // matched zero rows (AccessDeniedCode) still holds its object, so it goes to the
                // funnel and answers 404, never 204. So do a conflict (409) and any fault (500):
                // a 204 there would report a delete that did not happen. (The residue type was
                // caught above; it derives from BifrostExecutionError, so its catch MUST precede
                // this one.)
                _logger.LogDebug(ex, "DeleteObject target not visible to the caller (request {RequestId}).", requestId);
            }

            context.Response.StatusCode = 204;
            context.Response.Headers["x-amz-request-id"] = requestId;
        }

        /// <summary>
        /// Reads the request body into a buffer, bounded to <see cref="S3Options.MaxBodyBytes"/>
        /// as it streams so an undeclared/oversized/lying Content-Length can never make the
        /// endpoint buffer past the cap. (The seam takes a materialized byte[]; this bounds the
        /// materialization rather than eliminating it — see FileStorageService's remarks.)
        /// </summary>
        private async Task<byte[]> ReadBoundedBodyAsync(Stream body, CancellationToken cancellationToken)
        {
            var cap = _options.MaxBodyBytes;
            using var buffer = new MemoryStream();
            var rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(rented.AsMemory(), cancellationToken)) > 0)
                {
                    total += read;
                    if (total > cap)
                        throw S3ProtocolException.EntityTooLarge();
                    buffer.Write(rented, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return buffer.ToArray();
        }

        /// <summary>
        /// Collects the request's <c>x-amz-meta-*</c> headers into the user-metadata dictionary
        /// persisted with the object. Every key and value must be printable US-ASCII (so it can
        /// round-trip as a response header without a 500 or a header-injection risk) and the
        /// summed size is capped at <see cref="S3Options.MaxMetadataBytes"/>. Returns null when
        /// the request carries no user metadata.
        /// </summary>
        private IReadOnlyDictionary<string, string>? ReadUserMetadata(HttpRequest request)
        {
            Dictionary<string, string>? metadata = null;
            long totalBytes = 0;
            const string prefix = "x-amz-meta-";

            foreach (var header in request.Headers)
            {
                if (!header.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var name = header.Key[prefix.Length..];
                var value = header.Value.ToString();
                if (name.Length == 0)
                    throw S3ProtocolException.InvalidArgument("A user-metadata header name is empty.");
                if (!IsHeaderSafeAscii(name) || !IsHeaderSafeAscii(value))
                    throw S3ProtocolException.InvalidArgument("User metadata must be printable US-ASCII.");

                totalBytes += name.Length + value.Length;
                if (totalBytes > _options.MaxMetadataBytes)
                    throw S3ProtocolException.InvalidArgument("Your metadata headers exceed the maximum allowed metadata size.");

                metadata ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                metadata[name] = value;
            }

            return metadata;
        }

        // Printable ASCII only (0x20..0x7E): no control chars (CR/LF injection) and no
        // non-ASCII that cannot survive the response-header round trip.
        private static bool IsHeaderSafeAscii(string value)
        {
            foreach (var c in value)
                if (c is < ' ' or > '~')
                    return false;
            return true;
        }

        /// <summary>
        /// The object's <c>Content-Disposition</c>. A <c>response-content-disposition</c> in the query
        /// may name the file or ask for a download; it cannot make a type show in place that
        /// <see cref="FilePresentation"/> does not allow.
        /// </summary>
        private static string Disposition(HttpRequest request, string? contentType)
        {
            var asked = ContentDispositionHeaderValue.TryParse(request.Query["response-content-disposition"].ToString(), out var value) ? value : null;
            var name = asked is null ? null : HeaderUtilities.RemoveQuotes(asked.FileNameStar.HasValue ? asked.FileNameStar : asked.FileName).Value;
            var inline = asked is null || asked.DispositionType.Equals("inline", StringComparison.OrdinalIgnoreCase);
            return FilePresentation.For(contentType, name, inline).Disposition;
        }

        /// <summary>
        /// Writes the common object headers for a 200/206 (and the HEAD equivalents):
        /// content type, the served byte count, ETag, last-modified, Accept-Ranges,
        /// persisted user metadata, and — for a partial response — Content-Range.
        /// </summary>
        private static void WriteObjectHeaders(
            HttpContext context, FileObjectSeam.ResolvedFileObject obj, string requestId,
            long start, long count, long totalLength, bool partial)
        {
            var response = context.Response;
            // The type is the uploader's word and S3 clients read it back, so it is served as stored.
            // What a browser may show in place is FilePresentation's rule, whatever the request asks.
            response.ContentType = string.IsNullOrEmpty(obj.ContentType) ? "application/octet-stream" : obj.ContentType;
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.ContentDisposition = Disposition(context.Request, obj.ContentType);
            response.ContentLength = count;
            response.Headers.AcceptRanges = "bytes";
            response.Headers["x-amz-request-id"] = requestId;
            SetValidatorHeaders(response, obj);
            WriteUserMetadata(response, obj);

            if (partial)
                response.Headers.ContentRange = $"bytes {start}-{start + count - 1}/{totalLength}";
        }

        private static void WriteNotModified(HttpContext context, FileObjectSeam.ResolvedFileObject obj, string requestId)
        {
            var response = context.Response;
            response.StatusCode = 304;
            response.Headers["x-amz-request-id"] = requestId;
            response.Headers.AcceptRanges = "bytes";
            SetValidatorHeaders(response, obj);
            // 304 carries no body and no Content-Length.
        }

        private async Task WriteRangeNotSatisfiableAsync(HttpContext context, long totalLength, string requestId)
        {
            if (context.Response.HasStarted)
                return;

            context.Response.Clear();
            context.Response.StatusCode = 416;
            context.Response.ContentType = "application/xml";
            context.Response.Headers["x-amz-request-id"] = requestId;
            // Advertise the valid extent so a client can re-request within bounds.
            context.Response.Headers.ContentRange = $"bytes */{totalLength}";
            await context.Response.WriteAsync(
                S3XmlError.Write("InvalidRange", "The requested range is not satisfiable.", requestId),
                context.RequestAborted);
        }

        private static void SetValidatorHeaders(HttpResponse response, FileObjectSeam.ResolvedFileObject obj)
        {
            if (!string.IsNullOrEmpty(obj.ETag))
                response.Headers.ETag = $"\"{obj.ETag}\"";
            response.Headers.LastModified =
                UtcInstant.Of(obj.LastModified).ToString("R", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Emits the object's persisted custom metadata as <c>x-amz-meta-*</c> response
        /// headers. An entry whose key or value carries a CR/LF (or other control
        /// character) is skipped rather than written, so a poisoned pointer cannot
        /// inject a header or split the response.
        /// </summary>
        private static void WriteUserMetadata(HttpResponse response, FileObjectSeam.ResolvedFileObject obj)
        {
            foreach (var (name, value) in obj.CustomMetadata)
            {
                if (string.IsNullOrEmpty(name) || ContainsControlChar(name) || ContainsControlChar(value))
                    continue;
                response.Headers["x-amz-meta-" + name] = value;
            }
        }

        private static bool ContainsControlChar(string? value)
        {
            if (value is null)
                return false;
            foreach (var c in value)
                if (char.IsControl(c))
                    return true;
            return false;
        }

        private static int? ParseMaxKeys(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return null;
            // TryParse, never int.Parse: a malformed or out-of-range value maps to a
            // clean protocol error, never an escaping exception. Invariant 5: the style picks
            // the grammar and the invariant culture the glyphs, so the thread culture cannot
            // change what is accepted.
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                throw S3ProtocolException.InvalidArgument("max-keys is not a valid integer.");
            return value;
        }

        private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

        private static string OwnerId(IDictionary<string, object?> userContext)
            => userContext.TryGetValue("user_id", out var id) && id is not null
                ? id.ToString() ?? "bifrost"
                : "bifrost";

        private static async Task WriteXmlAsync(HttpContext context, string xml, string requestId)
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/xml";
            context.Response.Headers["x-amz-request-id"] = requestId;
            await context.Response.WriteAsync(xml, context.RequestAborted);
        }

        /// <summary>
        /// Enforces URL, header, and body size caps BEFORE any payload is buffered. The body
        /// cap is checked from Content-Length so an oversized upload is rejected without
        /// reading it (invariant: bound the cost of adversarial input up front).
        /// </summary>
        private void EnforceLimits(HttpRequest request)
        {
            var urlLength = (request.PathBase.Value?.Length ?? 0)
                + (request.Path.Value?.Length ?? 0)
                + (request.QueryString.Value?.Length ?? 0);
            if (urlLength > _options.MaxUrlLength)
                throw S3ProtocolException.InvalidArgument("Request URL is too long.");

            long headerBytes = 0;
            foreach (var header in request.Headers)
            {
                headerBytes += header.Key.Length;
                foreach (var value in header.Value)
                    headerBytes += value?.Length ?? 0;
                if (headerBytes > _options.MaxHeaderBytes)
                    throw S3ProtocolException.InvalidArgument("Request headers are too large.");
            }

            if (request.ContentLength is { } length && length > _options.MaxBodyBytes)
                throw S3ProtocolException.EntityTooLarge();
        }

        /// <summary>
        /// Raises the server's own request-body limit to <see cref="S3Options.MaxBodyBytes"/> for
        /// this request. Kestrel caps bodies at 30 MB by default and throws mid-read past it, so a
        /// PutObject between 30 MB and the declared 64 MiB failed with 500. The S3 caps
        /// (<see cref="EnforceLimits"/> from Content-Length, <see cref="ReadBoundedBodyAsync"/> on
        /// received bytes) stay the bound. Only a write surface reads a body, so a read-only
        /// endpoint keeps the server default. The feature is read-only once the body has started.
        /// </summary>
        private void RaiseServerBodyLimit(HttpContext context)
        {
            if (!_options.EnableWrites)
                return;
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                bodyLimit.MaxRequestBodySize = _options.MaxBodyBytes;
        }

        private static async Task WriteErrorAsync(HttpContext context, int status, string code, string message, string requestId)
        {
            if (context.Response.HasStarted)
                return;

            context.Response.Clear();
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/xml";
            context.Response.Headers["x-amz-request-id"] = requestId;
            await context.Response.WriteAsync(S3XmlError.Write(code, message, requestId), context.RequestAborted);
        }
    }
}
