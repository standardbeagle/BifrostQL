using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BifrostQL.Server.Transfers;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Files through the host over real connections: what a client is told of the store, and what is left
/// when either side goes away. The store is MinIO behind a proxy that breaks where a test says.
/// </summary>
public sealed partial class FileTransferTests
{
    // One slot each way, so a request that did not give its own back shows in the next one.
    private static readonly TransferLimits OneAtATime = TransferLimits.Default with { MaxUploads = 1, MaxDownloads = 1 };

    // More than the sockets between the two sides hold.
    private const int Large = 24 * 1024 * 1024;

    [SkippableTheory]
    [InlineData(Local)]
    [InlineData(S3)]
    public async Task ADownload_AnswersRangesAndHead_AlikeForEveryStore(string store)
    {
        await using var proxy = store == S3 ? new StoreProxy(MinioBucket.Endpoint()) : null;
        await using var host = await Host.StartAsync(store, options: new(Sockets: true, StoreAt: proxy?.Url));
        await host.AddDocAsync(Ann, Pdf);
        var url = await host.AddressAsync(Ann, "1", "ATTACHMENT");
        async Task<(HttpResponseMessage Reply, byte[] Bytes)> AskAsync(HttpMethod method, string? header = null, string? value = null)
        {
            using var request = new HttpRequestMessage(method, url);
            if (header is not null)
                request.Headers.TryAddWithoutValidation(header, value).Should().BeTrue();
            var reply = await host.Client.SendAsync(request);
            return (reply, await reply.Content.ReadAsByteArrayAsync());
        }

        foreach (var (range, from, to) in new[] { ("bytes=10-19", 10, 19), ("bytes=990-", 990, 999), ("bytes=-5", 995, 999), ("bytes=990-5000", 990, 999) })
        {
            proxy?.Heads.Clear();
            var (part, bytes) = await AskAsync(HttpMethod.Get, "Range", range);
            part.StatusCode.Should().Be(HttpStatusCode.PartialContent, range);
            part.Content.Headers.ContentRange!.ToString().Should().Be($"bytes {from}-{to}/{Declared}");
            bytes.Should().Equal(Pdf[from..(to + 1)]);
            if (proxy is not null)
                proxy.Heads.Where(h => h.StartsWith("GET ", StringComparison.Ordinal)).Should().ContainSingle()
                    .Which.Should().MatchRegex($"(?i)\r\nRange: bytes={from}-{to}\r\n", "the store is asked for these bytes only");
        }

        var (beyond, _) = await AskAsync(HttpMethod.Get, "Range", "bytes=1000-");
        beyond.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        beyond.Content.Headers.ContentRange!.ToString().Should().Be($"bytes */{Declared}");

        // Answered in full: several ranges, and conditions, since nothing of a file is ever cached.
        foreach (var (header, value) in new[] { ("Range", "bytes=0-1,5-6"), ("If-None-Match", "*"), ("If-Modified-Since", "Fri, 01 Jan 2100 00:00:00 GMT") })
        {
            var (whole, bytes) = await AskAsync(HttpMethod.Get, header, value);
            whole.StatusCode.Should().Be(HttpStatusCode.OK, header);
            whole.Headers.ETag.Should().BeNull();
            bytes.Should().Equal(Pdf);
        }

        proxy?.Heads.Clear();
        var (head, none) = await AskAsync(HttpMethod.Head);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Content.Headers.ContentLength.Should().Be(Declared);
        head.Content.Headers.ContentType!.ToString().Should().Be("application/pdf");
        head.Headers.AcceptRanges.Should().Equal("bytes");
        none.Should().BeEmpty();
        proxy?.Heads.Should().NotContain(h => h.StartsWith("GET ", StringComparison.Ordinal));
    }

    [SkippableTheory]
    [InlineData(Local, true)]
    [InlineData(S3, true)]
    [InlineData(Local, false)]
    [InlineData(S3, false)]
    public async Task AClientThatGoesAway_LeavesNothingStored_AndItsPlaceFree(string store, bool uploading)
    {
        await using var host = await Host.StartAsync(store, options: new(Sockets: true, Limits: OneAtATime));
        var bytes = Content(Large);
        Target? target = null;
        string address;
        if (uploading)
            address = (target = await host.TargetAsync(Ann, For(size: Large))).Url;
        else
        {
            await host.AddDocAsync(Ann, bytes);
            address = await host.AddressAsync(Ann, "1", "ATTACHMENT");
        }

        var url = new Uri(host.Client.BaseAddress!, address);
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(url.Host, url.Port);
            var stream = client.GetStream();
            var head = uploading
                ? $"PUT {url.PathAndQuery} HTTP/1.1\r\nHost: {url.Authority}\r\nContent-Type: application/pdf\r\nContent-Length: {Large}\r\n\r\n"
                : $"GET {url.PathAndQuery} HTTP/1.1\r\nHost: {url.Authority}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            if (uploading)
                await stream.WriteAsync(bytes.AsMemory(0, Large / 2));
            else
                await stream.ReadExactlyAsync(new byte[1024 * 1024]);
            (await BusyAsync(host, uploading, address)).Should().BeTrue("the transfer holds the only place");
        }

        await host.WaitAsync(async () => !await BusyAsync(host, uploading, address));
        if (uploading)
        {
            (await host.Bucket.FilesAsync()).Should().BeEmpty();
            (await host.PutAsync(target!, bytes)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        else
            (await (await host.GetAsync(address)).Content.ReadAsByteArrayAsync()).Length.Should().Be(Large);
        host.Logs.Lines.Should().NotContain(l => l.StartsWith("Error", StringComparison.Ordinal), "a client that left is no fault");
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreThatFailsMidUpload_KeepsNothing_AndTheUploadCanBeSentAgain(bool hangs)
    {
        await using var proxy = new StoreProxy(MinioBucket.Endpoint());
        await using var host = await Host.StartAsync(S3, options: new(Sockets: true, StoreAt: proxy.Url, Limits: OneAtATime));
        var bytes = Content(Large);
        var target = await host.TargetAsync(Ann, For(size: Large));

        proxy.Break(new("PUT", AfterSent: Large / 2, Hangs: hangs));
        var sending = host.PutAsync(target, bytes);
        await proxy.Broken.WaitAsync(TimeSpan.FromSeconds(30));
        if (hangs)
        {
            (await BusyAsync(host, uploading: true, target.Url)).Should().BeTrue("the transfer holds the only place");
            host.Clock.Advance(TransferLimits.Default.Deadline);
        }
        // The host may answer before it was sent the whole file, and close.
        var reply = await Record.ExceptionAsync(async () =>
        {
            using var answer = await sending.WaitAsync(TimeSpan.FromSeconds(60));
            answer.StatusCode.Should().Be(hangs ? HttpStatusCode.RequestTimeout : HttpStatusCode.InternalServerError);
            (await answer.Content.ReadAsStringAsync()).Should().Be(hangs ? "The transfer took too long." : "The transfer failed.");
        });
        (reply is null or HttpRequestException).Should().BeTrue($"{reply}");

        proxy.Heads.Where(h => h.StartsWith("PUT ", StringComparison.Ordinal)).Should().ContainSingle("the client's bytes cannot be sent twice");
        await host.WaitAsync(async () => !await BusyAsync(host, uploading: true, target.Url));
        (await host.Bucket.FilesAsync()).Should().BeEmpty();
        proxy.Mend();
        (await host.PutAsync(target, bytes)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        Ok(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));
    }

    [SkippableTheory]
    [InlineData("HEAD", 0, false)]
    [InlineData("HEAD", 0, true)]
    [InlineData("GET", 0, false)]
    [InlineData("GET", 0, true)]
    [InlineData("GET", Large / 2, false)]
    [InlineData("GET", Large / 2, true)]
    public async Task AStoreThatFailsDuringADownload_NeverLooksLikeAWholeFile_AndItsPlaceIsFree(string request, int afterReceived, bool hangs)
    {
        await using var proxy = new StoreProxy(MinioBucket.Endpoint());
        await using var host = await Host.StartAsync(S3, options: new(Sockets: true, StoreAt: proxy.Url, Limits: OneAtATime));
        await host.AddDocAsync(Ann, Content(Large));
        var address = await host.AddressAsync(Ann, "1", "ATTACHMENT");

        // Every attempt of the SDK's own fails alike.
        proxy.Break(new(request, AfterReceived: afterReceived, Hangs: hangs));
        var getting = Record.ExceptionAsync(async () =>
        {
            using var answer = await host.GetAsync(address);
            answer.StatusCode.Should().Be(hangs ? HttpStatusCode.RequestTimeout : HttpStatusCode.InternalServerError);
            answer.Content.Headers.Contains("Content-Disposition").Should().BeFalse();
        });
        await proxy.Broken.WaitAsync(TimeSpan.FromSeconds(30));
        if (hangs)
            host.Clock.Advance(TransferLimits.Default.Deadline);
        var failure = await getting.WaitAsync(TimeSpan.FromSeconds(60));
        if (afterReceived > 0)
            failure.Should().BeOfType<HttpRequestException>("part of the file was sent: only a cut connection can say it is not all");
        else
            failure.Should().BeNull();

        proxy.Mend();
        await host.WaitAsync(async () => !await BusyAsync(host, uploading: false, address));
        (await (await host.GetAsync(address)).Content.ReadAsByteArrayAsync()).Length.Should().Be(Large);
    }

    [SkippableFact]
    public async Task NothingAClientIsTold_NamesTheStore()
    {
        await using var proxy = new StoreProxy(MinioBucket.Endpoint());
        await using var host = await Host.StartAsync(S3, options: new(Sockets: true, StoreAt: proxy.Url));
        string[] ofTheStore = [((MinioBucket)host.Bucket).Name, new Uri(proxy.Url).Authority, $"{Prefix}/", Staging, "s3:", "x-amz", "minio", "bifrost_ci", "<Error"];
        void Check(string what, string text)
        {
            foreach (var word in ofTheStore)
                text.Should().NotContainEquivalentOf(word, what);
        }
        async Task<string> CheckAsync(string what, HttpResponseMessage reply)
        {
            var body = await reply.Content.ReadAsStringAsync();
            Check(what, $"{reply.Headers}{reply.Content.Headers}{(reply.IsSuccessStatusCode ? "" : body)}");
            return body;
        }
        string Said(JsonDocument reply)
        {
            var text = reply.RootElement.ToString();
            Check(text, text);
            return text;
        }
        const string everything = "{ _fileDownload(table: \"docs\", column: \"file\", recordId: \"1\"DISPOSITION) " +
            "{ fileKey originalName contentType size accessUrl uploadedAt expiresAt } docs { data { file } } }";

        var target = await host.TargetAsync(Ann, For());
        Check("the target", $"{target}{string.Join(',', target.Headers)}");
        await CheckAsync("a wrong size", await host.PutAsync(target, Content(Declared + 1), chunked: true));
        await CheckAsync("a stored file", await host.PutAsync(target, Pdf));
        await CheckAsync("a second file", await host.PutAsync(target, Pdf));
        Said(await host.PostAsync(InsertQuery, Ann, Row(target.Token)));
        foreach (var disposition in new[] { "", ", disposition: INLINE", ", disposition: ATTACHMENT" })
        {
            Said(await host.PostAsync(everything.Replace("DISPOSITION", disposition), Ann));
            var url = Ok(await host.PostAsync(everything.Replace("DISPOSITION", disposition), Ann)).GetProperty("_fileDownload").GetProperty("accessUrl").GetString()!;
            url.Should().StartWith("/_blob?s=");
            await CheckAsync("a download", await host.GetAsync(url));
        }
        var address = await host.AddressAsync(Ann, "1", null);
        using (var beyond = new HttpRequestMessage(HttpMethod.Get, address) { Headers = { Range = new RangeHeaderValue(5000, null) } })
            await CheckAsync("a range past the end", await host.Client.SendAsync(beyond));

        // The store's own refusal, then no store at all.
        var sent = await host.SendAsync(Ann, Pdf);
        var open = await host.TargetAsync(Ann, For());
        proxy.Break(new("*", Answer: "<Error><Code>AccessDenied</Code><BucketName>" + ((MinioBucket)host.Bucket).Name + "</BucketName></Error>"));
        for (var i = 0; i < 2; i++)
        {
            (await CheckAsync("an upload", await host.PutAsync(open, Pdf))).Should().Be("The transfer failed.");
            (await CheckAsync("a download", await host.GetAsync(address))).Should().Be("The transfer failed.");
            Said(await host.PostAsync(InsertQuery, Ann, Row(sent.Token, "Other"))).Should().Contain("errors");
            await proxy.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task AColumnWithoutTheSetting_KeepsTheStoresOwnAddress_WhenNoDispositionIsAsked()
    {
        await using var host = await Host.StartAsync(S3);
        Ok(await host.PostAsync("mutation { inline_docs(insert: { file: null }) }", Ann));
        Ok(await host.PostAsync(
            "mutation($f: Upload) { _fileUpload(table: \"inline_docs\", column: \"file\", recordId: \"1\", file: $f, contentType: \"application/pdf\") { size } }",
            Ann, new { f = Convert.ToBase64String(Pdf) }));
        async Task<string> AddressAsync(string disposition) => Ok(await host.PostAsync(
            $"{{ _fileDownload(table: \"inline_docs\", column: \"file\", recordId: \"1\"{disposition}) {{ accessUrl }} }}", Ann))
            .GetProperty("_fileDownload").GetProperty("accessUrl").GetString()!;

        var plain = await AddressAsync("");
        plain.Should().StartWith(MinioBucket.Endpoint()).And.Contain("X-Amz-Signature");
        (await (await host.GetAsync(plain)).Content.ReadAsByteArrayAsync()).Should().Equal(Pdf);
        var shown = await AddressAsync(", disposition: ATTACHMENT");
        shown.Should().StartWith("/_blob?s=");
        (await (await host.GetAsync(shown)).Content.ReadAsByteArrayAsync()).Should().Equal(Pdf);
    }

    // An upload address nobody was given takes a place as any other does, and is answered at once.
    private static async Task<bool> BusyAsync(Host host, bool uploading, string address)
    {
        using var request = uploading
            ? new HttpRequestMessage(HttpMethod.Put, "/_upload/" + new string('A', address.Length - "/_upload/".Length)) { Content = new ByteArrayContent([]) }
            : new HttpRequestMessage(HttpMethod.Get, "/_blob?s=x");
        using var reply = await host.Client.SendAsync(request);
        reply.StatusCode.Should().BeOneOf(HttpStatusCode.ServiceUnavailable, HttpStatusCode.NotFound);
        return reply.StatusCode == HttpStatusCode.ServiceUnavailable;
    }

    /// <summary>
    /// Where the store fails: on requests of <paramref name="Method"/> (<c>*</c>: all), once this many
    /// bytes went up or came down. It answers <paramref name="Answer"/>, hangs or closes the connection.
    /// </summary>
    private sealed record Fault(string Method, int AfterSent = 0, int AfterReceived = 0, bool Hangs = false, string? Answer = null);

    private sealed class StoreProxy : IAsyncDisposable
    {
        private readonly Uri _store;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private volatile Fault? _fault;
        private TaskCompletionSource _broken = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StoreProxy(string store)
        {
            _store = new Uri(store);
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _accepting = AcceptAsync();
        }

        public string Url { get; }

        /// <summary>The heads of the requests sent to the store.</summary>
        public ConcurrentQueue<string> Heads { get; } = new();

        /// <summary>Ends when the fault first struck.</summary>
        public Task Broken => _broken.Task;

        public void Break(Fault fault)
        {
            _broken = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Heads.Clear();
            _fault = fault;
        }

        public void Mend() => _fault = null;

        private async Task AcceptAsync()
        {
            var running = new List<Task>();
            try
            {
                while (true)
                    running.Add(RunAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            await Task.WhenAll(running);
        }

        private async Task RunAsync(TcpClient client)
        {
            using var _ = client;
            using var store = new TcpClient();
            try
            {
                await store.ConnectAsync(_store.Host, _store.Port, _stop.Token);
                var (near, far) = (client.GetStream(), store.GetStream());
                var (method, sent, received) = ("", 0, 0);
                bool Strikes(bool down) => _fault is { } f && (f.Method == "*" || f.Method == method)
                    && (down ? f.AfterReceived > 0 && received >= f.AfterReceived : f.AfterReceived == 0 && sent >= f.AfterSent);
                async Task PumpAsync(NetworkStream from, NetworkStream to, bool down)
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0)
                    {
                        if (down)
                            received += read;
                        else
                        {
                            var start = Encoding.ASCII.GetString(buffer, 0, Math.Min(read, 8));
                            // The next request of a kept connection starts a piece of its own: it waits for the last answer.
                            if (new[] { "PUT /", "GET /", "HEAD /", "DELETE /", "POST /" }.Any(start.StartsWith))
                            {
                                var text = Encoding.ASCII.GetString(buffer, 0, read);
                                Heads.Enqueue(text[..(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)]);
                                (method, sent, received) = (start[..start.IndexOf(' ')], 0, 0);
                            }
                            sent += read;
                        }
                        if (Strikes(down))
                        {
                            var fault = _fault!;
                            _broken.TrySetResult();
                            if (fault.Hangs)
                                await Task.Delay(Timeout.Infinite, _stop.Token);
                            if (fault.Answer is { } answer)
                                await near.WriteAsync(Encoding.ASCII.GetBytes(
                                    $"HTTP/1.1 403 Forbidden\r\nContent-Type: application/xml\r\nContent-Length: {answer.Length}\r\nConnection: close\r\n\r\n{answer}"));
                            return;
                        }
                        await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                    }
                }
                await await Task.WhenAny(PumpAsync(near, far, down: false), PumpAsync(far, near, down: true));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
        }
    }
}
