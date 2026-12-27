using System.Buffers;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using BifrostQL.Core.Storage;

namespace BifrostQL.Aws;

/// <summary>
/// One <c>PUT</c> of a body that is read once, as it arrives, and kept nowhere. The SDK's own needs a
/// stream it can rewind to sign, checksum or retry, so BifrostQL signs the request and sends it itself.
///
/// <para>The request declares the file's length and its last piece is held back until the source has
/// ended exactly there. A body that is short, long or cut off therefore never completes the request,
/// and S3 stores nothing of a request that is not complete.</para>
/// </summary>
internal static partial class S3StreamedPut
{
    // No time limit of its own: the caller's token is the deadline of the whole transfer. No redirect,
    // which would need the body again.
    private static readonly HttpMessageInvoker Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    /// <summary>
    /// Sends <paramref name="content"/> to <paramref name="address"/>, signed for a body of
    /// <paramref name="size"/> bytes and <c>If-None-Match: *</c>. A failure names no address: its text
    /// reaches the host's log, and the address is a permission.
    /// </summary>
    public static async Task<ReceiveOutcome> SendAsync(string address, Stream content, long size, CancellationToken cancellationToken)
    {
        using var body = new Body(content, size);
        using var request = new HttpRequestMessage(HttpMethod.Put, address) { Content = body };
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        // A store that refuses the request says so before it is sent a file.
        request.Headers.ExpectContinue = true;
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, cancellationToken);
        }
        catch (Exception) when (body.IsWrongSize)
        {
            return ReceiveOutcome.WrongSize;
        }
        catch (Exception) when (body.SourceFailure is not null)
        {
            // The sender's failure, not the store's: the caller tells them apart.
            body.SourceFailure.Throw();
            throw;
        }
        using (response)
        {
            if (response.IsSuccessStatusCode)
                return ReceiveOutcome.Stored;
            // 409: another request to the same key is storing its file at this moment.
            if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                return ReceiveOutcome.AlreadyStored;
            throw new IOException(
                $"The store answered {(int)response.StatusCode} {await ErrorCodeAsync(response, cancellationToken)} to an upload.");
        }
    }

    // S3's word for the failure and nothing else of its answer, which repeats the bucket and the key.
    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var start = new byte[1024];
        var read = await stream.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, cancellationToken);
        return ErrorCode().Match(System.Text.Encoding.UTF8.GetString(start, 0, read)) is { Success: true } match
            ? match.Groups[1].Value
            : "(no error code)";
    }

    [GeneratedRegex("<Code>([A-Za-z]{1,64})</Code>")]
    private static partial Regex ErrorCode();

    private sealed class Body : HttpContent
    {
        private readonly Stream _source;
        private readonly long _size;
        private bool _sent;

        public Body(Stream source, long size)
        {
            _source = source;
            _size = size;
            Headers.ContentLength = size;
        }

        /// <summary>The source ended before the declared size or went on past it.</summary>
        public bool IsWrongSize { get; private set; }

        /// <summary>What reading the source threw.</summary>
        public ExceptionDispatchInfo? SourceFailure { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            if (_sent)
                throw new InvalidOperationException("The body of an upload can be sent only once.");
            _sent = true;
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long total = 0;
                while (total < _size)
                {
                    var read = await ReadAsync(buffer, cancellationToken);
                    total += read;
                    if (read == 0 || total > _size || (total == _size && await HasMoreAsync(cancellationToken)))
                    {
                        IsWrongSize = true;
                        throw new IOException("The body is not the declared size.");
                    }
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private async Task<bool> HasMoreAsync(CancellationToken cancellationToken)
            => await ReadAsync(new byte[1], cancellationToken) > 0;

        private async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            try
            {
                return await _source.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception ex)
            {
                SourceFailure = ExceptionDispatchInfo.Capture(ex);
                throw;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _size;
            return true;
        }
    }
}
