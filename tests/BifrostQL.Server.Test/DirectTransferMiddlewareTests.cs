using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage.DirectTransfer;
using BifrostQL.Server.Test.S3;
using BifrostQL.Server.Transfers;
using FluentAssertions;
using GraphQL;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// The limits of the two transfer routes, which take no session: how much of a body is read, how
    /// many transfers run at once, how long one may take, and what a sealed address serves.
    /// </summary>
    [Collection(ErrorSinkLoggerCollection.Name)]
    public sealed class DirectTransferMiddlewareTests : IAsyncLifetime
    {
        private const int Size = 1000;

        private readonly string _bucket = Directory.CreateTempSubdirectory("bifrost-transfers-").FullName;
        private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
        private readonly EphemeralDataProtectionProvider _keys = new();
        private S3ListingRealDbHarness _harness = null!;

        public async Task InitializeAsync()
            => _harness = await S3ListingRealDbHarness.StartAsync(nameof(DirectTransferMiddlewareTests), new[]
            {
                $":root {{ storage: `bucket:{_bucket};provider:local`; file-upload-store: main.uploads }}",
                "main.uploads { visibility: hidden }",
                "main.docs.file { file: `type:document;upload:direct` }",
            }, new[]
            {
                "CREATE TABLE docs (id INTEGER PRIMARY KEY, file TEXT)",
                """
                CREATE TABLE uploads (
                    token_hash TEXT PRIMARY KEY, tenant TEXT NOT NULL, caller TEXT NOT NULL, table_name TEXT NOT NULL,
                    column_name TEXT NOT NULL, file_key TEXT NOT NULL, size INTEGER NOT NULL, content_type TEXT NOT NULL,
                    original_name TEXT, created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT)
                """,
            });

        public async Task DisposeAsync()
        {
            await _harness.DisposeAsync();
            Directory.Delete(_bucket, recursive: true);
        }

        private DirectTransferMiddleware Middleware(DirectTransferLimits? limits = null) => new(
            _ => Task.CompletedTask, Endpoints, Routes(), limits ?? DirectTransferLimits.Default,
            NullLogger<DirectTransferMiddleware>.Instance, _clock);

        private DirectTransferRoutes Routes(IDataProtectionProvider? keys = null) => new(keys ?? _keys, _clock, request: null);

        private PathCache<Inputs> Endpoints => _harness.Services.GetRequiredService<PathCache<Inputs>>();

        private async Task<string> OpenUploadAsync()
        {
            var inputs = await Endpoints.GetValueAsync("/graphql");
            var store = UploadStore.Of((IDbModel)inputs["model"]!, (IDbConnFactory)inputs["connFactory"]!)!;
            var secret = UploadToken.RouteSecretOf(UploadToken.New());
            await store.InsertAsync(new UploadRecord(
                UploadToken.HashOfRouteSecret(secret), new UploadOwner("", "ann"), "main.docs", "file",
                $"staged/docs/file/{UploadToken.NewObjectName()}", Size, "image/png", null, Used: false),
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
            var context = new DefaultHttpContext();
            var query = address.IndexOf('?');
            context.Request.Method = "GET";
            context.Request.Path = address[..query];
            context.Request.QueryString = new QueryString(address[query..]);
            context.Request.Headers.Range = range;
            context.Response.Body = new MemoryStream();
            await Middleware().InvokeAsync(context);
            return context.Response;
        }

        private string[] Files() => Directory.GetFiles(_bucket, "*", SearchOption.AllDirectories);

        [Fact]
        public async Task An_address_made_in_the_endpoints_branch_starts_where_the_routes_are_mounted()
        {
            var context = new DefaultHttpContext();
            context.Request.PathBase = "/app";
            context.Request.Path = "/graphql";
            var routes = new DirectTransferRoutes(_keys, _clock, new HttpContextAccessor { HttpContext = context });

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
            var middleware = Middleware(DirectTransferLimits.Default with { MaxUploads = 1 });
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
        public async Task An_upload_that_never_ends_is_ended_at_the_deadline_and_leaves_nothing()
        {
            var middleware = Middleware(DirectTransferLimits.Default with { MaxUploads = 1 });
            var stuck = new Gate(new byte[Size]);
            var address = await OpenUploadAsync();
            var context = Put(address, stuck);
            var running = middleware.InvokeAsync(context);
            await stuck.Reading;

            _clock.Advance(DirectTransferLimits.Default.Deadline);
            await running.WaitAsync(TimeSpan.FromSeconds(30));

            context.Response.StatusCode.Should().Be(408);
            Files().Should().BeEmpty();
            var again = Put(address, new MemoryStream(new byte[Size]));
            await middleware.InvokeAsync(again);
            again.Response.StatusCode.Should().Be(204, "the place is free and the address still good");
        }

        [Fact]
        public async Task An_address_sealed_with_other_keys_opens_nothing()
        {
            var file = await StoreAsync("image/png");

            (await GetAsync(Routes(new EphemeralDataProtectionProvider()).DownloadAddress(file, TimeSpan.FromMinutes(5))))
                .StatusCode.Should().Be(404);
            (await GetAsync(Routes().DownloadAddress(file, TimeSpan.FromMinutes(5)))).StatusCode.Should().Be(200);
        }

        [Theory]
        [InlineData("text/html", true, "application/octet-stream", "attachment", true)]
        [InlineData("image/svg+xml", true, "application/octet-stream", "attachment", true)]
        [InlineData("application/xhtml+xml", false, "application/octet-stream", "attachment", true)]
        [InlineData("image/png", true, "image/png", "inline", true)]
        [InlineData("image/png", false, "image/png", "attachment", true)]
        // A PDF viewer needs its own scripts; the browser runs them in the viewer, not in this origin.
        [InlineData("application/pdf", true, "application/pdf", "inline", false)]
        public async Task What_is_served_can_run_nothing_here(string stored, bool inline, string type, string disposition, bool sandboxed)
        {
            var file = await StoreAsync(stored) with { Inline = inline };

            var response = await GetAsync(Routes().DownloadAddress(file, TimeSpan.FromMinutes(5)));

            response.StatusCode.Should().Be(200);
            response.ContentType.Should().Be(type);
            response.Headers.ContentDisposition.ToString().Should().StartWith(disposition);
            response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
            response.Headers.CacheControl.ToString().Should().Be("private, no-store");
            response.Headers["Referrer-Policy"].ToString().Should().Be("no-referrer");
            response.Headers.ContentSecurityPolicy.ToString().Should().Be(sandboxed ? "default-src 'none'; sandbox" : "");
        }

        [Fact]
        public async Task A_range_past_the_end_is_refused_with_the_size()
        {
            var response = await GetAsync(Routes().DownloadAddress(await StoreAsync("image/png"), TimeSpan.FromMinutes(5)), $"bytes={Size}-");

            response.StatusCode.Should().Be(416);
            response.Headers.ContentRange.ToString().Should().Be($"bytes */{Size}");
        }

        private async Task<SharedFile> StoreAsync(string type)
        {
            Directory.CreateDirectory(Path.Combine(_bucket, "docs"));
            await File.WriteAllBytesAsync(Path.Combine(_bucket, "docs", "1"), new byte[Size]);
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
