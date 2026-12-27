using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.Transfers;
using BifrostQL.Server.Test.S3;
using BifrostQL.Server.Transfers;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// The limits of the two transfer routes, which take no session: how much of a body is read, how
    /// many transfers run at once, how long one may take, and what a sealed address serves.
    /// </summary>
    [Collection(ErrorSinkLoggerCollection.Name)]
    public sealed class TransferMiddlewareTests : IAsyncLifetime
    {
        private const int Size = 1000;

        private readonly string _bucket = Directory.CreateTempSubdirectory("bifrost-transfers-").FullName;
        private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
        private readonly EphemeralDataProtectionProvider _keys = new();
        private S3ListingRealDbHarness _harness = null!;

        public async ValueTask InitializeAsync()
            => _harness = await S3ListingRealDbHarness.StartAsync(nameof(TransferMiddlewareTests), new[]
            {
                $":root {{ storage: `bucket:{_bucket};provider:local`; file-upload-store: main.uploads }}",
                "main.uploads { visibility: hidden }",
                "main.docs.file { file: `type:document;upload:hosted` }",
                "main.drafts { visibility: hidden }",
                "main.drafts.file { file: `type:document` }",
            }, new[]
            {
                "CREATE TABLE docs (id INTEGER PRIMARY KEY, file TEXT, title TEXT)",
                "CREATE TABLE drafts (id INTEGER PRIMARY KEY, file TEXT)",
                """
                CREATE TABLE uploads (
                    token_hash TEXT PRIMARY KEY, tenant TEXT NOT NULL, caller TEXT NOT NULL, table_name TEXT NOT NULL,
                    column_name TEXT NOT NULL, file_key TEXT NOT NULL, size INTEGER NOT NULL, content_type TEXT NOT NULL,
                    original_name TEXT, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT)
                """,
            });

        public async ValueTask DisposeAsync()
        {
            await _harness.DisposeAsync();
            Directory.Delete(_bucket, recursive: true);
        }

        private TransferMiddleware Middleware(
            TransferLimits? limits = null, PathCache<Inputs>? endpoints = null, ILogger<TransferMiddleware>? logger = null) => new(
            _ => Task.CompletedTask, endpoints ?? Endpoints, Routes(), limits ?? TransferLimits.Default,
            logger ?? NullLogger<TransferMiddleware>.Instance, _clock);

        private TransferRoutes Routes(IDataProtectionProvider? keys = null) => new(keys ?? _keys, _clock, request: null);

        private PathCache<Inputs> Endpoints => _harness.Services.GetRequiredService<PathCache<Inputs>>();

        private async Task<string> OpenUploadAsync(string caller = "ann")
        {
            var inputs = await Endpoints.GetValueAsync("/graphql");
            var store = UploadStore.Of((IDbModel)inputs["model"]!, (IDbConnFactory)inputs["connFactory"]!)!;
            var secret = UploadToken.RouteSecretOf(UploadToken.New());
            await store.InsertAsync(new UploadRecord(
                UploadToken.HashOfRouteSecret(secret), new UploadOwner("", caller), "main.docs", "file",
                $".bifrost-staging/docs/file/{UploadToken.NewObjectName()}", Size, "image/png", null, Used: false),
                _clock.GetUtcNow(), _clock.GetUtcNow().AddMinutes(15), default);
            return "/_upload/" + secret;
        }

        private static DefaultHttpContext Put(string path, Stream body)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "PUT";
            context.Request.Path = path;
            context.Request.ContentType = "image/png";
            context.Request.Body = body;
            context.Response.Body = new MemoryStream();
            return context;
        }

        private async Task<HttpResponse> GetAsync(string address, string? range = null)
        {
            var context = Get(address);
            context.Request.Headers.Range = range;
            await Middleware().InvokeAsync(context);
            return context.Response;
        }

        private static DefaultHttpContext Get(string address)
        {
            var context = new DefaultHttpContext();
            var query = address.IndexOf('?');
            context.Request.Method = "GET";
            context.Request.Path = address[..query];
            context.Request.QueryString = new QueryString(address[query..]);
            context.Response.Body = new MemoryStream();
            return context;
        }

        private DateTimeOffset In5Minutes => _clock.GetUtcNow().AddMinutes(5);

        private string[] Files() => Directory.GetFiles(_bucket, "*", SearchOption.AllDirectories);

        [Fact]
        public async Task An_address_made_in_the_endpoints_branch_starts_where_the_routes_are_mounted()
        {
            var context = new DefaultHttpContext();
            context.Request.PathBase = "/app";
            context.Request.Path = "/graphql";
            var routes = new TransferRoutes(_keys, _clock, new HttpContextAccessor { HttpContext = context });

            await Middleware().InvokeAsync(context);
            context.Request.PathBase = "/app/graphql";

            routes.UploadAddress("secret").Should().Be("/app/_upload/secret");
        }

        [Fact]
        public async Task An_endless_body_is_cut_off_just_past_the_declared_size()
        {
            var body = new CountingStream(new Endless());
            var context = Put(await OpenUploadAsync(), body);

            await Middleware().InvokeAsync(context);

            context.Response.StatusCode.Should().Be(400);
            context.Response.Body.Position = 0;
            new StreamReader(context.Response.Body).ReadToEnd().Should().NotContain($"{Size}");
            body.BytesRead.Should().BeLessThanOrEqualTo(Size + 64 * 1024);
            Files().Should().BeEmpty();
        }

        [Fact]
        public async Task A_body_for_an_unknown_address_is_not_read()
        {
            var body = new CountingStream(new Endless());
            var context = Put("/_upload/" + UploadToken.New(), body);

            await Middleware().InvokeAsync(context);

            context.Response.StatusCode.Should().Be(404);
            body.BytesRead.Should().Be(0);
        }

        [Fact]
        public async Task Uploads_past_the_limit_are_told_to_wait_and_a_finished_one_frees_its_place()
        {
            var middleware = Middleware(TransferLimits.Default with { MaxUploads = 1 });
            var slow = new Gate(new byte[Size]);
            var first = middleware.InvokeAsync(Put(await OpenUploadAsync(), slow));
            await slow.Reading;

            var second = await OpenUploadAsync();
            var refused = Put(second, new MemoryStream(new byte[Size]));
            await middleware.InvokeAsync(refused);
            refused.Response.StatusCode.Should().Be(503);
            refused.Response.Headers.RetryAfter.ToString().Should().Be("5");

            slow.Open();
            await first;
            var retried = Put(second, new MemoryStream(new byte[Size]));
            await middleware.InvokeAsync(retried);
            retried.Response.StatusCode.Should().Be(204);
            Files().Should().HaveCount(2);
        }

        [Fact]
        public async Task One_address_takes_one_request_at_a_time_and_one_file()
        {
            var middleware = Middleware();
            var address = await OpenUploadAsync();
            var slow = new Gate(new byte[Size]);
            var first = Put(address, slow);
            var running = middleware.InvokeAsync(first);
            await slow.Reading;

            var second = Put(address, new CountingStream(new Endless()));
            await middleware.InvokeAsync(second);
            second.Response.StatusCode.Should().Be(409);
            ((CountingStream)second.Request.Body).BytesRead.Should().Be(0);

            slow.Open();
            await running;
            first.Response.StatusCode.Should().Be(204);
            var third = Put(address, new MemoryStream(Enumerable.Repeat((byte)7, Size).ToArray()));
            await middleware.InvokeAsync(third);
            third.Response.StatusCode.Should().Be(412);
            File.ReadAllBytes(Files().Should().ContainSingle().Subject).Should().Equal(new byte[Size]);
        }

        [Fact]
        public async Task Slow_uploads_of_one_caller_leave_room_for_another()
        {
            var middleware = Middleware(TransferLimits.Default with { MaxUploads = 3, MaxUploadsPerCaller = 1 });
            var slow = new Gate(new byte[Size]);
            var running = middleware.InvokeAsync(Put(await OpenUploadAsync(), slow));
            await slow.Reading;

            var anns = Put(await OpenUploadAsync(), new MemoryStream(new byte[Size]));
            await middleware.InvokeAsync(anns);
            anns.Response.StatusCode.Should().Be(503);
            anns.Response.Headers.RetryAfter.ToString().Should().Be("5");
            var bobs = Put(await OpenUploadAsync("bob"), new MemoryStream(new byte[Size]));
            await middleware.InvokeAsync(bobs);
            bobs.Response.StatusCode.Should().Be(204);

            slow.Open();
            await running;
            var retried = Put(await OpenUploadAsync(), new MemoryStream(new byte[Size]));
            await middleware.InvokeAsync(retried);
            retried.Response.StatusCode.Should().Be(204);
        }

        [Fact]
        public async Task Slow_downloads_of_one_caller_leave_room_for_another()
        {
            var middleware = Middleware(TransferLimits.Default with { MaxDownloadsPerCaller = 1 });
            var file = await StoreAsync("image/png");
            var slow = new GatedWriter();
            var running = middleware.InvokeAsync(Get(file with { Caller = new("acme", "ann") }, slow));
            await slow.Writing;

            var anns = Get(file with { Caller = new("acme", "ann") }, new MemoryStream());
            await middleware.InvokeAsync(anns);
            anns.Response.StatusCode.Should().Be(503);
            // Two tenants may name a user alike.
            foreach (var caller in new UploadOwner?[] { new("acme", "bob"), new("globex", "ann"), null })
            {
                var other = Get(file with { Caller = caller }, new MemoryStream());
                await middleware.InvokeAsync(other);
                other.Response.StatusCode.Should().Be(200);
            }

            slow.Open();
            await running;
            var again = Get(file with { Caller = new("acme", "ann") }, new MemoryStream());
            await middleware.InvokeAsync(again);
            again.Response.StatusCode.Should().Be(200);

            HttpContext Get(SharedFile what, Stream answer)
            {
                var context = new DefaultHttpContext();
                var address = Routes().DownloadAddress(what, In5Minutes);
                context.Request.Method = "GET";
                context.Request.Path = "/_blob";
                context.Request.QueryString = new QueryString(address[address.IndexOf('?')..]);
                context.Response.Body = answer;
                return context;
            }
        }

        [Fact]
        public async Task A_download_address_names_the_tenant_and_the_caller_it_was_made_for()
        {
            var model = (IDbModel)(await Endpoints.GetValueAsync("/graphql"))["model"]!;
            var table = model.Tables.Single(t => t.DbName == "docs");
            async Task<UploadOwner?> SealedForAsync(object? tenant, object? user)
            {
                var address = await new DownloadAddresses(new FileStorageService()).AddressAsync(
                    Routes(), "/graphql", table, table.ColumnLookup["file"], model, new FileMetadata { FileKey = "docs/1" }, "INLINE",
                    new Dictionary<string, object?> { ["tenant_id"] = tenant, ["user_id"] = user }, 5, In5Minutes, default);
                return Routes().Open(address[(address.IndexOf('=') + 1)..])!.Caller;
            }

            (await SealedForAsync("acme", "ann")).Should().Be(new UploadOwner("acme", "ann"));
            (await SealedForAsync("globex", "ann")).Should().Be(new UploadOwner("globex", "ann"));
            (await SealedForAsync("acme", null)).Should().BeNull();
            // All such callers would share one name.
            foreach (var list in new Func<Task>[] { () => SealedForAsync("acme", new[] { "ann" }), () => SealedForAsync(new[] { "acme", "globex" }, "ann") })
                (await list.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        }

        [Fact]
        public async Task Options_names_the_methods_and_says_nothing_of_the_address()
        {
            foreach (var path in new[] { await OpenUploadAsync(), "/_upload/unknown" })
            {
                var context = Put(path, new MemoryStream());
                context.Request.Method = "OPTIONS";

                await Middleware().InvokeAsync(context);

                context.Response.StatusCode.Should().Be(204);
                context.Response.Headers.Allow.ToString().Should().Be("PUT, OPTIONS");
            }
        }

        [Theory]
        [InlineData("main.docs", "title")]
        [InlineData("main.drafts", "file")] // hidden
        [InlineData("main.gone", "file")]
        public async Task A_sealed_address_serves_only_a_file_column_of_a_visible_table(string table, string column)
        {
            var file = await StoreAsync("image/png") with { Table = table, Column = column };

            (await GetAsync(Routes().DownloadAddress(file, In5Minutes))).StatusCode.Should().Be(404);
        }

        [Fact]
        public async Task An_upload_that_never_ends_is_ended_at_the_deadline_and_leaves_nothing()
        {
            var middleware = Middleware(TransferLimits.Default with { MaxUploads = 1 });
            var stuck = new Gate(new byte[Size]);
            var address = await OpenUploadAsync();
            var context = Put(address, stuck);
            var running = middleware.InvokeAsync(context);
            await stuck.Reading;

            _clock.Advance(TransferLimits.Default.Deadline);
            await running.WaitAsync(TimeSpan.FromSeconds(30));

            context.Response.StatusCode.Should().Be(408);
            Files().Should().BeEmpty();
            var again = Put(address, new MemoryStream(new byte[Size]));
            await middleware.InvokeAsync(again);
            again.Response.StatusCode.Should().Be(204, "the place is free and the address still good");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_request_waits_for_its_endpoint_no_longer_than_its_limit_and_the_load_goes_on(bool upload)
        {
            var load = new TaskCompletionSource<Inputs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var endpoints = new PathCache<Inputs>();
            endpoints.AddLoader("/graphql", () => load.Task);
            var middleware = Middleware(TransferLimits.Default with { MaxUploads = 1, MaxDownloads = 1 }, endpoints);
            var address = upload
                ? await OpenUploadAsync()
                : Routes().DownloadAddress(await StoreAsync("image/png"), _clock.GetUtcNow().AddHours(1));
            HttpContext Request() => upload ? Put(address, new MemoryStream(new byte[Size])) : Get(address);

            var late = Request();
            var running = middleware.InvokeAsync(late);
            // Anyone can ask for an upload that is not there; a download's address was made here.
            _clock.Advance(upload ? TransferLimits.Default.Lookup : TransferLimits.Default.Deadline);
            await running.WaitAsync(TimeSpan.FromSeconds(30));
            late.Response.StatusCode.Should().Be(upload ? 503 : 408);

            using var hungUp = new CancellationTokenSource();
            var gone = Request();
            gone.RequestAborted = hungUp.Token;
            running = middleware.InvokeAsync(gone);
            await hungUp.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(30));

            load.SetResult(await Endpoints.GetValueAsync("/graphql"));
            var served = Request();
            await middleware.InvokeAsync(served);
            served.Response.StatusCode.Should().Be(upload ? 204 : 200, "the only place is free and the load was not given up");
        }

        [Fact]
        public async Task An_upload_does_not_wait_for_an_endpoint_that_is_not_its_own()
        {
            var endpoints = new PathCache<Inputs>();
            endpoints.AddLoader("/a-loading", () => new TaskCompletionSource<Inputs>().Task);
            endpoints.AddLoader("/b-down", () => Task.FromException<Inputs>(new IOException("The database is down.")));
            endpoints.AddLoader("/graphql", () => Endpoints.GetValueAsync("/graphql"));
            await endpoints.GetValueAsync("/graphql");
            var context = Put(await OpenUploadAsync(), new MemoryStream(new byte[Size]));

            await Middleware(endpoints: endpoints).InvokeAsync(context).WaitAsync(TimeSpan.FromSeconds(30));

            context.Response.StatusCode.Should().Be(204);
        }

        [Fact]
        public async Task An_upload_that_may_be_an_unreachable_endpoints_is_to_be_tried_again_and_logged_once()
        {
            var down = true;
            var endpoints = new PathCache<Inputs>();
            endpoints.AddLoader("/down", () => down
                ? Task.FromException<Inputs>(new IOException("The database is down."))
                : Endpoints.GetValueAsync("/graphql"));
            endpoints.AddLoader("/graphql", () => Endpoints.GetValueAsync("/graphql"));
            var log = new LineLog();
            var middleware = Middleware(endpoints: endpoints, logger: log);
            var secret = UploadToken.New();
            async Task<HttpResponse> SendAsync()
            {
                var context = Put("/_upload/" + secret, new MemoryStream(new byte[Size]));
                await middleware.InvokeAsync(context);
                return context.Response;
            }

            for (var i = 0; i < 3; i++)
            {
                var response = await SendAsync();
                response.StatusCode.Should().Be(503);
                response.Headers.RetryAfter.ToString().Should().Be("5");
            }
            log.Lines.Should().ContainSingle(l => l.Level > LogLevel.Debug).Which.Level.Should().Be(LogLevel.Warning);

            down = false;
            (await SendAsync()).StatusCode.Should().Be(404);
            down = true;
            endpoints.Reset("/down");
            (await SendAsync()).StatusCode.Should().Be(503);
            log.Lines.Count(l => l.Level == LogLevel.Warning).Should().Be(2, "it went away a second time");
            log.Lines.Should().NotContain(l => l.Text.Contains(secret));
        }

        private sealed class LineLog : ILogger<TransferMiddleware>
        {
            public List<(LogLevel Level, string Text)> Lines { get; } = new();

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format)
                => Lines.Add((level, $"{format(state, exception)} {exception}"));
        }

        [Theory]
        [InlineData(true)] // the caller hung up
        [InlineData(false)] // the database went away
        public async Task A_target_that_fails_after_it_was_recorded_does_not_count(bool cancelled)
        {
            var inputs = await Endpoints.GetValueAsync("/graphql");
            var (model, connections) = ((IDbModel)inputs["model"]!, (IDbConnFactory)inputs["connFactory"]!);
            var table = model.Tables.Single(t => t.DbName == "docs");
            using var request = new CancellationTokenSource();
            var opened = 0;
            var failing = Substitute.For<IDbConnFactory>();
            failing.Dialect.Returns(connections.Dialect);
            failing.GetConnection().Returns(_ =>
            {
                // The second is the count's.
                if (++opened == 2 && cancelled)
                    request.Cancel();
                else if (opened == 2)
                    throw new InvalidOperationException("The database is gone.");
                return connections.GetConnection();
            });

            var act = () => new TokenUploads(new FileStorageService(), _clock).IssueAsync(
                model, failing, new Dictionary<string, object?> { ["user_id"] = "ann" }, Routes(),
                table, table.ColumnLookup["file"], "a.png", "image/png", Size, request.Token);

            if (cancelled)
                await act.Should().ThrowAsync<OperationCanceledException>();
            else
                await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("The database is gone.");
            opened.Should().Be(3);
            (await UploadStore.Of(model, connections)!.CountHeldAsync(new UploadOwner("", "ann"), default)).Should().Be(0);
        }

        [Fact]
        public void A_limit_that_lets_nothing_through_is_refused_when_the_host_starts()
        {
            var ok = TransferLimits.Default;
            foreach (var limits in new[]
                {
                    ok with { MaxUploads = 0 }, ok with { MaxDownloads = 0 }, ok with { MaxUploadsPerCaller = 0 },
                    ok with { MaxDownloadsPerCaller = -1 }, ok with { Deadline = TimeSpan.Zero }, ok with { Lookup = TimeSpan.Zero },
                    ok with { Deadline = Timeout.InfiniteTimeSpan },
                })
            {
                var start = () => Middleware(limits);
                start.Should().Throw<ArgumentOutOfRangeException>(limits.ToString());
            }
        }

        [Fact]
        public async Task A_file_removed_while_it_is_being_answered_is_not_found()
        {
            var address = Routes().DownloadAddress(await StoreAsync("image/png") with { Inline = false }, In5Minutes);
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = "/_blob";
            context.Request.QueryString = new QueryString(address[address.IndexOf('?')..]);
            context.Request.Headers.Range = "bytes=0-9";
            // The answer's stream is first asked for between the look at the file and its opening.
            context.Features.Set<IHttpResponseBodyFeature>(new RemovingBody(Path.Combine(_bucket, "docs", "1")));

            await Middleware().InvokeAsync(context);

            context.Response.StatusCode.Should().Be(404);
            context.Response.ContentType.Should().StartWith("text/plain");
            context.Response.Headers.Should().NotContainKeys("Content-Disposition", "Content-Range", "Accept-Ranges", "Content-Length");
        }

        private sealed class RemovingBody(string file) : StreamResponseBodyFeature(new MemoryStream()), IHttpResponseBodyFeature
        {
            Stream IHttpResponseBodyFeature.Stream
            {
                get
                {
                    File.Delete(file);
                    return Stream;
                }
            }
        }

        [Fact]
        public async Task An_address_sealed_with_other_keys_opens_nothing()
        {
            var file = await StoreAsync("image/png");

            (await GetAsync(Routes(new EphemeralDataProtectionProvider()).DownloadAddress(file, In5Minutes)))
                .StatusCode.Should().Be(404);
            (await GetAsync(Routes().DownloadAddress(file, In5Minutes))).StatusCode.Should().Be(200);
        }

        [Theory]
        [InlineData("text/html", true, "application/octet-stream", "attachment", Sandboxed)]
        [InlineData("image/svg+xml", true, "application/octet-stream", "attachment", Sandboxed)]
        [InlineData("application/xhtml+xml", false, "application/octet-stream", "attachment", Sandboxed)]
        [InlineData("image/png", true, "image/png", "inline", Sandboxed)]
        [InlineData("image/png", false, "image/png", "attachment", Sandboxed)]
        // A browser opens no PDF viewer in a sandbox; the viewer runs a PDF's scripts outside this origin.
        [InlineData("application/pdf", true, "application/pdf", "inline", "base-uri 'none'; form-action 'none'")]
        // Bytes that are not the type they claim.
        [InlineData("image/png", true, "application/octet-stream", "attachment", Sandboxed, "<script>")]
        [InlineData("application/pdf", true, "application/octet-stream", "attachment", Sandboxed, "<script>")]
        public async Task What_is_served_can_run_nothing_here(
            string stored, bool inline, string type, string disposition, string policy, string? starts = null)
        {
            var file = await StoreAsync(stored, starts) with { Inline = inline };

            var response = await GetAsync(Routes().DownloadAddress(file, In5Minutes));

            response.StatusCode.Should().Be(200);
            response.ContentType.Should().Be(type);
            response.Headers.ContentDisposition.ToString().Should().StartWith(disposition);
            response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
            response.Headers.CacheControl.ToString().Should().Be("private, no-store");
            response.Headers["Referrer-Policy"].ToString().Should().Be("no-referrer");
            response.Headers.ContentSecurityPolicy.ToString().Should().Be(policy);
        }

        [Fact]
        public async Task A_range_past_the_end_is_refused_with_the_size()
        {
            var response = await GetAsync(Routes().DownloadAddress(await StoreAsync("image/png"), In5Minutes), $"bytes={Size}-");

            response.StatusCode.Should().Be(416);
            response.Headers.ContentRange.ToString().Should().Be($"bytes */{Size}");
        }

        private const string Sandboxed = "default-src 'none'; sandbox";

        private async Task<SharedFile> StoreAsync(string type, string? starts = null)
        {
            Directory.CreateDirectory(Path.Combine(_bucket, "docs"));
            var bytes = new byte[Size];
            System.Text.Encoding.Latin1.GetBytes(starts ?? (type == "application/pdf" ? "%PDF-1.7" : "\u0089PNG")).CopyTo(bytes, 0);
            await File.WriteAllBytesAsync(Path.Combine(_bucket, "docs", "1"), bytes);
            return new SharedFile("/graphql", "main.docs", "file", "docs/1", "name", type, Inline: true);
        }

        private sealed class Endless : MemoryStream
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                buffer.Span.Clear();
                return ValueTask.FromResult(buffer.Length);
            }
        }

        /// <summary>An answer whose reader takes nothing until <see cref="Open"/> is called.</summary>
        private sealed class GatedWriter : MemoryStream
        {
            private readonly TaskCompletionSource _writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Writing => _writing.Task;
            public void Open() => _open.SetResult();

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _writing.TrySetResult();
                await _open.Task.WaitAsync(cancellationToken);
                Write(buffer.Span);
            }
        }

        /// <summary>A body whose bytes come only once <see cref="Open"/> is called.</summary>
        private sealed class Gate(byte[] bytes) : MemoryStream(bytes)
        {
            private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Reading => _reading.Task;
            public void Open() => _open.SetResult();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _reading.TrySetResult();
                await _open.Task.WaitAsync(cancellationToken);
                return Read(buffer.Span);
            }
        }
    }
}
