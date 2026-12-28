using System.Net;
using System.Net.Sockets;
using System.Text;
using Amazon.S3;
using BifrostQL.Core.Storage;

namespace BifrostQL.Core.Test.Storage;

/// <summary>
/// What S3StorageProvider's streamed upload does with a store that fails, against a socket that plays
/// one: what a real store does with a good request is MinIO's to show (FileTransferTests).
/// </summary>
public class S3StreamedPutTests
{
    [Fact]
    public async Task ABody_IsSentAsOneRequestOfItsLength()
    {
        await using var store = new Store(async (request, stream) =>
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
            var body = new byte[5];
            await stream.ReadExactlyAsync(body);
            request.Body = body;
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
        });

        var outcome = await store.Provider.ReceiveAsync(store.Bucket, "docs/x", new Trickle([1, 2, 3, 4, 5]), 5);

        Assert.Equal(ReceiveOutcome.Stored, outcome);
        var request = Assert.Single(store.Requests);
        Assert.Equal([1, 2, 3, 4, 5], request.Body);
        Assert.Contains("Content-Length: 5\r\n", request.Head);
        Assert.Contains("If-None-Match: *\r\n", request.Head);
        Assert.DoesNotContain("Transfer-Encoding", request.Head);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(200_000)]
    public async Task ABodyOfAnotherLength_NeverCompletesTheRequest(int sent)
    {
        const int declared = 5;
        await using var store = new Store(async (request, stream) =>
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
            request.Body = await ReadToEndAsync(stream);
        });

        // This store never answers: a request it took for complete would wait for good.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var outcome = await store.Provider.ReceiveAsync(store.Bucket, "docs/x", new Trickle(new byte[sent]), declared, limit.Token);

        Assert.Equal(ReceiveOutcome.WrongSize, outcome);
        await store.DisposeAsync();
        Assert.True(Assert.Single(store.Requests).Body.Length < declared, "a store that has the whole length stores the file");
    }

    [Theory]
    [InlineData("412 Precondition Failed")]
    [InlineData("409 Conflict")]
    public async Task AKeyThatIsTaken_IsAnsweredWithoutSendingTheFile(string status)
    {
        await using var store = new Store((_, stream) =>
            stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\n\r\n")).AsTask());
        // .NET sends a body of up to 1 KiB all the same, to keep the connection.
        var body = new Trickle(new byte[2000]);

        Assert.Equal(ReceiveOutcome.AlreadyStored, await store.Provider.ReceiveAsync(store.Bucket, "docs/x", body, 2000));
        Assert.Equal(0, body.Position);
    }

    // The body is the client's, read once: a second request could only send what is left of it.
    [Theory]
    [InlineData("drop")]
    [InlineData("503")]
    [InlineData("307")]
    public async Task AFailedRequest_IsNotRepeated_AndItsErrorNamesNoAddress(string failure)
    {
        await using var store = new Store(async (_, stream) =>
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
            await stream.ReadExactlyAsync(new byte[3]);
            if (failure == "307")
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 307 Temporary Redirect\r\nLocation: /elsewhere\r\nContent-Length: 0\r\n\r\n"));
            if (failure == "503")
            {
                const string answer = "<Error><Code>SlowDown</Code><BucketName>secret-bucket</BucketName></Error>";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 503 Service Unavailable\r\nContent-Length: {answer.Length}\r\n\r\n{answer}"));
            }
        });

        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => store.Provider.ReceiveAsync(store.Bucket, "docs/x", new Trickle([1, 2, 3]), 3));

        Assert.Single(store.Requests);
        Assert.DoesNotContain("secret-bucket", error.ToString());
        Assert.DoesNotContain("X-Amz", error.ToString());
        if (failure == "503")
            Assert.Contains("503 SlowDown", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreThatHangs_IsLeftAtTheCallersDeadline(bool afterTheBody)
    {
        var hangs = new TaskCompletionSource();
        await using var store = new Store(async (_, stream) =>
        {
            if (afterTheBody)
            {
                await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
                await stream.ReadExactlyAsync(new byte[3]);
            }
            hangs.SetResult();
            await ReadToEndAsync(stream);
        });
        using var deadline = new CancellationTokenSource();

        var sending = store.Provider.ReceiveAsync(store.Bucket, "docs/x", new Trickle([1, 2, 3]), 3, deadline.Token);
        await hangs.Task;
        await deadline.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        Assert.Single(store.Requests);
    }

    [Fact]
    public async Task ASenderThatFails_IsToldApartFromTheStore()
    {
        await using var store = new Store(async (request, stream) =>
        {
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());
            request.Body = await ReadToEndAsync(stream);
        });

        await Assert.ThrowsAsync<EndOfStreamException>(
            () => store.Provider.ReceiveAsync(store.Bucket, "docs/x", new Trickle([1, 2, 3], failsAt: 2), 3));
    }

    private static async Task<byte[]> ReadToEndAsync(Stream stream)
    {
        var all = new MemoryStream();
        try
        {
            await stream.CopyToAsync(all);
        }
        catch (IOException) { } // A reset ends it as well as a close.
        return all.ToArray();
    }

    /// <summary>A forward-only body that comes a byte at a time at first, as one off a network may.</summary>
    private sealed class Trickle(byte[] bytes, int failsAt = int.MaxValue) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= failsAt)
                throw new EndOfStreamException("The sender went away.");
            return base.ReadAsync(Position < 8 ? buffer[..1] : buffer, cancellationToken);
        }
    }

    private sealed class Request
    {
        public string Head = "";
        public byte[] Body = [];
    }

    private sealed class Store : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<Request, NetworkStream, Task> _answer;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private readonly List<Task> _answering = [];

        public List<Request> Requests { get; } = [];
        public StorageBucketConfig Bucket { get; }
        public S3StorageProvider Provider { get; }

        public Store(Func<Request, NetworkStream, Task> answer)
        {
            _answer = answer;
            _listener.Start();
            var url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            Bucket = new StorageBucketConfig { BucketName = "secret-bucket", ProviderType = "s3", EndpointUrl = url };
            Provider = new S3StorageProvider(_ => new AmazonS3Client(
                new Amazon.Runtime.BasicAWSCredentials("id", "secret"),
                new AmazonS3Config { ServiceURL = url, ForcePathStyle = true, AuthenticationRegion = "us-east-1" }));
            _accepting = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _answering.Add(AnswerAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
            catch (OperationCanceledException) { }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one) == 0)
                        return;
                    head.Append((char)one[0]);
                }
                var request = new Request { Head = head.ToString() };
                Requests.Add(request);
                await _answer(request, stream);
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Stopped first, the listener would refuse an accept that the loop is just about to start.
            await _stop.CancelAsync();
            await _accepting;
            _listener.Stop();
            _stop.Dispose();
            // A sender that never lets go fails the test, not the run.
            await Task.WhenAll(_answering).WaitAsync(TimeSpan.FromSeconds(30));
        }
    }
}
