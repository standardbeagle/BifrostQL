using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using BifrostQL.Core.Storage;

namespace BifrostQL.Aws;

public sealed class S3StorageProvider : IHostedTransferProvider, IPresignedTransferProvider
{
    private readonly Func<StorageBucketConfig, IAmazonS3> _clientFactory;

    public S3StorageProvider() : this(CreateClient)
    {
    }

    // The seam tests use to observe the requests a read sends without an S3 endpoint.
    internal S3StorageProvider(Func<StorageBucketConfig, IAmazonS3> clientFactory)
    {
        _clientFactory = clientFactory;
    }

    public string ProviderType => "s3";

    public async Task<string> UploadAsync(
        StorageBucketConfig bucketConfig,
        string fileKey,
        byte[] content,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        var key = NormalizeKey(bucketConfig.GetFullPath(fileKey));
        using var client = _clientFactory(bucketConfig);
        await using var stream = new MemoryStream(content);

        var request = new PutObjectRequest
        {
            BucketName = bucketConfig.BucketName,
            Key = key,
            InputStream = stream,
            ContentType = contentType,
        };

        await client.PutObjectAsync(request, cancellationToken);

        // Return a stable storage reference, never a presigned URL: a presigned
        // GET is a short-lived capability, and persisting it (as the upload path
        // once did) leaves a dead credential in the column JSON and every
        // history/CDC/audit copy (finding M25). Access URLs are computed on
        // read via GetPresignedUrlAsync with a clamped expiry.
        return $"s3://{bucketConfig.BucketName}/{key}";
    }

    public async Task<byte[]> DownloadAsync(
        StorageBucketConfig bucketConfig,
        string fileKey,
        CancellationToken cancellationToken = default)
    {
        var key = NormalizeKey(bucketConfig.GetFullPath(fileKey));
        using var client = _clientFactory(bucketConfig);
        GetObjectResponse response;
        try
        {
            response = await client.GetObjectAsync(bucketConfig.BucketName, key, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw ObjectNotFound(fileKey, ex);
        }
        using var _ = response;
        await using var output = new MemoryStream();
        await response.ResponseStream.CopyToAsync(output, cancellationToken);
        return output.ToArray();
    }

    /// <summary>
    /// Streams the object straight from the GET response; nothing is buffered. The returned
    /// stream owns the response and the client and disposes both.
    /// </summary>
    public Task<Stream> OpenReadAsync(
        StorageBucketConfig bucketConfig,
        string fileKey,
        CancellationToken cancellationToken = default)
        => OpenObjectStreamAsync(bucketConfig, fileKey, range: null, cancellationToken);

    /// <summary>
    /// Asks S3 for exactly the requested bytes with a <c>Range</c> header, so a range read
    /// transfers only those bytes instead of downloading the object. A zero-length read
    /// sends no request: a <c>Range</c> cannot express an empty range.
    /// </summary>
    public Task<Stream> OpenReadRangeAsync(
        StorageBucketConfig bucketConfig,
        string fileKey,
        long offset,
        long count,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
            return Task.FromResult<Stream>(new MemoryStream(Array.Empty<byte>(), writable: false));
        return OpenObjectStreamAsync(bucketConfig, fileKey, new ByteRange(offset, offset + count - 1), cancellationToken);
    }

    /// <summary>
    /// An absent object is reported as <see cref="FileNotFoundException"/>, as the local provider
    /// reports it, so a caller tells "no such object" from a storage fault the same way for both.
    /// </summary>
    private static FileNotFoundException ObjectNotFound(string fileKey, Exception inner)
        => new($"File not found: {fileKey}", inner);

    private async Task<Stream> OpenObjectStreamAsync(
        StorageBucketConfig bucketConfig, string fileKey, ByteRange? range, CancellationToken cancellationToken)
    {
        var key = NormalizeKey(bucketConfig.GetFullPath(fileKey));
        var client = _clientFactory(bucketConfig);
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = bucketConfig.BucketName,
                Key = key,
                ByteRange = range,
            }, cancellationToken);
            return new S3ObjectReadStream(response, client);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            client.Dispose();
            throw ObjectNotFound(fileKey, ex);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task DeleteAsync(
        StorageBucketConfig bucketConfig,
        string fileKey,
        CancellationToken cancellationToken = default)
    {
        var key = NormalizeKey(bucketConfig.GetFullPath(fileKey));
        using var client = _clientFactory(bucketConfig);
        await client.DeleteObjectAsync(bucketConfig.BucketName, key, cancellationToken);
    }

    public async Task<bool> ExistsAsync(
        StorageBucketConfig bucketConfig,
        string fileKey,
        CancellationToken cancellationToken = default)
    {
        var key = NormalizeKey(bucketConfig.GetFullPath(fileKey));
        using var client = _clientFactory(bucketConfig);
        try
        {
            await client.GetObjectMetadataAsync(bucketConfig.BucketName, key, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public Task<string> GetPresignedUrlAsync(
        StorageBucketConfig bucketConfig,
        string fileKey,
        int expirationMinutes = 15,
        bool forUpload = false)
    {
        var key = NormalizeKey(bucketConfig.GetFullPath(fileKey));
        using var client = _clientFactory(bucketConfig);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = bucketConfig.BucketName,
            Key = key,
            Verb = forUpload ? HttpVerb.PUT : HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(expirationMinutes),
            Protocol = ProtocolOf(bucketConfig),
        };

        return Task.FromResult(client.GetPreSignedURL(request));
    }

    public async Task<StoredObject?> StatAsync(
        StorageBucketConfig bucketConfig, string fileKey, CancellationToken cancellationToken = default)
    {
        using var client = _clientFactory(bucketConfig);
        try
        {
            var head = await client.GetObjectMetadataAsync(
                bucketConfig.BucketName, NormalizeKey(bucketConfig.GetFullPath(fileKey)), cancellationToken);
            return new StoredObject(head.ContentLength, head.ETag?.Trim('"'));
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// A server-side copy: S3 refuses it when the source's entity tag is no longer the measured one,
    /// so the copy is the object whose size was checked, whatever a still valid upload URL sends
    /// meanwhile. The metadata is replaced, so no header the uploader set follows it. A store that
    /// reports no entity tag is refused: nothing would hold the copy to the measured object.
    /// </summary>
    public async Task<StoredObject> CopyAsync(
        StorageBucketConfig bucketConfig, string sourceKey, StoredObject source, string destinationKey,
        string contentType, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(source.ETag))
            throw new InvalidOperationException("The store reported no entity tag for the upload, so a copy cannot be held to it.");
        using var client = _clientFactory(bucketConfig);
        var response = await client.CopyObjectAsync(new CopyObjectRequest
        {
            SourceBucket = bucketConfig.BucketName,
            SourceKey = NormalizeKey(bucketConfig.GetFullPath(sourceKey)),
            DestinationBucket = bucketConfig.BucketName,
            DestinationKey = NormalizeKey(bucketConfig.GetFullPath(destinationKey)),
            ETagToMatch = $"\"{source.ETag}\"",
            MetadataDirective = S3MetadataDirective.REPLACE,
            ContentType = contentType,
        }, cancellationToken);
        return new StoredObject(source.Size, response.ETag?.Trim('"') ?? source.ETag);
    }

    /// <summary>
    /// The signature covers <c>If-None-Match: *</c>, which has S3, R2 and MinIO refuse (412) to replace
    /// an object already there. Once the staged object is gone the address works again until it
    /// expires; what it stores then is a file no row can name.
    /// </summary>
    public Task<PresignedUpload> CreateUploadUrlAsync(
        StorageBucketConfig bucketConfig, string fileKey, string contentType, long size, DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new PresignedUpload(
            SignPut(bucketConfig, fileKey, contentType, size, expiresAt),
            new Dictionary<string, string> { ["Content-Type"] = contentType, ["If-None-Match"] = "*" }));

    /// <summary>
    /// Streams the body into one signed <c>PUT</c> (<see cref="S3StreamedPut"/>). The address is made for
    /// that request and never leaves the host. The staged object is stored without a type: only the
    /// copy of it a row names has one.
    /// </summary>
    public Task<ReceiveOutcome> ReceiveAsync(
        StorageBucketConfig bucketConfig, string fileKey, Stream content, long size, CancellationToken cancellationToken = default)
    {
        // Judged when the request arrives, so the expiry only has to outlast a difference between clocks.
        var address = SignPut(bucketConfig, fileKey, contentType: null, size, DateTimeOffset.UtcNow.AddMinutes(15));
        return S3StreamedPut.SendAsync(address, content, size, cancellationToken);
    }

    private string SignPut(StorageBucketConfig bucketConfig, string fileKey, string? contentType, long size, DateTimeOffset expiresAt)
    {
        using var client = _clientFactory(bucketConfig);
        var request = new GetPreSignedUrlRequest
        {
            BucketName = bucketConfig.BucketName,
            Key = NormalizeKey(bucketConfig.GetFullPath(fileKey)),
            Verb = HttpVerb.PUT,
            Expires = expiresAt.UtcDateTime,
            Protocol = ProtocolOf(bucketConfig),
            ContentType = contentType,
        };
        request.Headers.ContentLength = size;
        request.Headers["If-None-Match"] = "*";
        return client.GetPreSignedURL(request);
    }

    /// <summary>Nothing to remove: S3 keeps nothing of a <c>PUT</c> that did not complete.</summary>
    public Task DiscardPartialAsync(
        StorageBucketConfig bucketConfig, string fileKey, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task<string> CreateDownloadUrlAsync(
        StorageBucketConfig bucketConfig, string fileKey, string? contentDisposition, string? contentType, DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        using var client = _clientFactory(bucketConfig);
        return Task.FromResult(client.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = bucketConfig.BucketName,
            Key = NormalizeKey(bucketConfig.GetFullPath(fileKey)),
            Verb = HttpVerb.GET,
            Expires = expiresAt.UtcDateTime,
            Protocol = ProtocolOf(bucketConfig),
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
                ContentDisposition = contentDisposition,
                ContentType = contentType,
            },
        }));
    }

    // The SDK signs an https address unless told otherwise, which a store served over plain http
    // (a local MinIO) does not answer.
    private static Protocol ProtocolOf(StorageBucketConfig config)
        => config.EndpointUrl?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true ? Protocol.HTTP : Protocol.HTTPS;

    public async Task<IReadOnlyList<FileFolderEntry>> ListFolderAsync(
        StorageBucketConfig bucketConfig,
        string folderKey,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        var prefix = NormalizeFolderPrefix(bucketConfig.GetFullPath(folderKey ?? ""));
        using var client = _clientFactory(bucketConfig);
        var entries = new List<FileFolderEntry>();
        string? continuationToken = null;

        do
        {
            var response = await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucketConfig.BucketName,
                Prefix = prefix,
                Delimiter = recursive ? null : "/",
                ContinuationToken = continuationToken,
            }, cancellationToken);

            foreach (var commonPrefix in response.CommonPrefixes ?? [])
            {
                entries.Add(new FileFolderEntry
                {
                    Name = LastPathSegment(commonPrefix.TrimEnd('/')),
                    Key = StripConfiguredPrefix(bucketConfig, commonPrefix.TrimEnd('/')),
                    IsFolder = true,
                    Url = $"s3://{bucketConfig.BucketName}/{commonPrefix}",
                });
            }

            foreach (var s3Object in response.S3Objects ?? [])
            {
                if (string.Equals(s3Object.Key, prefix, StringComparison.Ordinal))
                    continue;

                entries.Add(new FileFolderEntry
                {
                    Name = LastPathSegment(s3Object.Key),
                    Key = StripConfiguredPrefix(bucketConfig, s3Object.Key),
                    IsFolder = false,
                    Size = s3Object.Size,
                    LastModified = s3Object.LastModified,
                    Url = $"s3://{bucketConfig.BucketName}/{s3Object.Key}",
                });
            }

            continuationToken = response.IsTruncated == true ? response.NextContinuationToken : null;
        } while (!string.IsNullOrWhiteSpace(continuationToken));

        return entries
            .OrderBy(e => e.IsFolder ? 0 : 1)
            .ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IAmazonS3 CreateClient(StorageBucketConfig config)
    {
        var s3Config = new AmazonS3Config
        {
            ForcePathStyle = config.UsePathStyle,
        };

        if (!string.IsNullOrWhiteSpace(config.EndpointUrl))
            s3Config.ServiceURL = config.EndpointUrl;
        else if (!string.IsNullOrWhiteSpace(config.Region))
            s3Config.RegionEndpoint = RegionEndpoint.GetBySystemName(config.Region);

        return new AmazonS3Client(s3Config);
    }

    private static string NormalizeKey(string key)
    {
        var normalized = key.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("../", StringComparison.Ordinal)
            || normalized == ".."
            || normalized.EndsWith("/..", StringComparison.Ordinal))
            throw FileStorageErrors.InvalidStorageKey("S3 key must not contain parent directory traversal.");
        return normalized;
    }

    private static string NormalizeFolderPrefix(string key)
    {
        var normalized = NormalizeKey(key);
        if (string.IsNullOrWhiteSpace(normalized))
            return "";
        return normalized.EndsWith("/", StringComparison.Ordinal) ? normalized : normalized + "/";
    }

    private static string LastPathSegment(string key)
    {
        var trimmed = key.Trim('/');
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    private static string StripConfiguredPrefix(StorageBucketConfig config, string key)
    {
        var prefix = config.PathPrefix?.Trim('/').Replace('\\', '/');
        return !string.IsNullOrWhiteSpace(prefix) && key.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)
            ? key[(prefix.Length + 1)..]
            : key;
    }
}
