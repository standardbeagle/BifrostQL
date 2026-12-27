using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using BifrostQL.Integration.Test.Perf;
using FluentAssertions;
using Xunit.Abstractions;

namespace BifrostQL.Integration.Test;

public sealed partial class FileTransferTests(ITestOutputHelper output)
{
    private const int Measured = 25 * 1024 * 1024;

    /// <summary>
    /// What it costs that a file passes through the host: 25 MiB up and down, one and 32 at once, over
    /// real connections to MinIO on the same machine, through the host and by presigned address. The
    /// client makes and drops the bytes as they go, so the memory shown is the server's (and the
    /// client's sockets', which share the process).
    /// </summary>
    [PerfFact]
    public async Task ThroughTheHost_AgainstPresigned()
    {
        foreach (var store in new[] { Presigned, S3 })
        {
            await using var host = await Host.StartAsync(store, options: new(Sockets: true));
            using var client = new HttpClient { BaseAddress = host.Client.BaseAddress, Timeout = Timeout.InfiniteTimeSpan };
            foreach (var atOnce in new[] { 1, 32 })
            {
                // Each caller has a share of 8 uploads.
                var callers = Enumerable.Range(0, atOnce).Select(i => Ann with { User = $"user{i / 8}" }).ToList();
                var (up, down) = (new List<Sample>(), new List<Sample>());
                for (var round = -1; round < (atOnce == 1 ? 9 : 5); round++)
                {
                    var targets = new List<Target>();
                    foreach (var caller in callers)
                        targets.Add(await host.TargetAsync(caller, For(size: Measured)));
                    var sent = await MeasureAsync(targets.Select(t => (Func<Task>)(async () =>
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Put, t.Url) { Content = new Generated(Measured) };
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                        foreach (var (name, value) in t.Headers.Where(h => h.Key != "Content-Type"))
                            request.Headers.TryAddWithoutValidation(name, value);
                        using var reply = await client.SendAsync(request);
                        reply.IsSuccessStatusCode.Should().BeTrue($"{reply.StatusCode}");
                    })));
                    var addresses = new List<string>();
                    for (var i = 0; i < atOnce; i++)
                    {
                        Ok(await host.PostAsync(InsertQuery, callers[i], Row(targets[i].Token, $"{atOnce}/{round}/{i}")));
                        var id = (await host.RowsAsync("SELECT MAX(id) AS id FROM docs")).Single()["id"]!;
                        addresses.Add(await host.AddressAsync(callers[i], id, "ATTACHMENT"));
                    }
                    var got = await MeasureAsync(addresses.Select(a => (Func<Task>)(async () =>
                    {
                        using var reply = await client.GetAsync(a, HttpCompletionOption.ResponseHeadersRead);
                        reply.StatusCode.Should().Be(HttpStatusCode.OK);
                        await using var body = await reply.Content.ReadAsStreamAsync();
                        var buffer = new byte[64 * 1024];
                        long total = 0;
                        for (int read; (read = await body.ReadAsync(buffer)) > 0;)
                            total += read;
                        total.Should().Be(Measured);
                    })));
                    // The bucket would fill the machine's disk otherwise.
                    await host.ExecAsync("DELETE FROM docs");
                    await ((MinioBucket)host.Bucket).ClearAsync();
                    if (round < 0)
                        continue;
                    up.Add(sent);
                    down.Add(got);
                }
                Report(store, "up", atOnce, up);
                Report(store, "down", atOnce, down);
            }
        }
    }

    private sealed record Sample(double Milliseconds, double HeapMiB, double WorkingSetMiB, double AllocatedMiB);

    private void Report(string store, string way, int atOnce, List<Sample> samples)
    {
        double Median(Func<Sample, double> of) => samples.Select(of).Order().ElementAt(samples.Count / 2);
        output.WriteLine($"PERF {(store == S3 ? "host" : "presigned"),-9} {way,-4} x{atOnce,-2}: median {Median(s => s.Milliseconds),7:F0} ms " +
            $"(min {samples.Min(s => s.Milliseconds):F0}, max {samples.Max(s => s.Milliseconds):F0}); peak above the start: heap {samples.Max(s => s.HeapMiB):F1} MiB, " +
            $"working set {samples.Max(s => s.WorkingSetMiB):F1} MiB; allocated {Median(s => s.AllocatedMiB):F1} MiB; {samples.Count} rounds");
    }

    private static async Task<Sample> MeasureAsync(IEnumerable<Func<Task>> transfers)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        static long WorkingSet()
        {
            using var process = Process.GetCurrentProcess();
            return process.WorkingSet64;
        }
        var (heap, working, allocated) = (GC.GetTotalMemory(false), WorkingSet(), GC.GetTotalAllocatedBytes());
        var (heapPeak, workingPeak) = (heap, working);
        using var done = new CancellationTokenSource();
        var watching = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                heapPeak = Math.Max(heapPeak, GC.GetTotalMemory(false));
                workingPeak = Math.Max(workingPeak, WorkingSet());
                await Task.Delay(10);
            }
        });
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(transfers.Select(t => Task.Run(t)));
        var elapsed = clock.Elapsed.TotalMilliseconds;
        await done.CancelAsync();
        await watching;
        const double mib = 1024 * 1024;
        return new(elapsed, (heapPeak - heap) / mib, (workingPeak - working) / mib, (GC.GetTotalAllocatedBytes() - allocated) / mib);
    }

    /// <summary>A body made while it is sent.</summary>
    private sealed class Generated(int size) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var piece = Content(64 * 1024);
            for (var left = size; left > 0; left -= piece.Length)
                await stream.WriteAsync(piece.AsMemory(0, Math.Min(left, piece.Length)));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = size;
            return true;
        }
    }
}
