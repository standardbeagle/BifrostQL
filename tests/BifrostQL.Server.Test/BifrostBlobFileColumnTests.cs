using System.Security.Claims;
using BifrostQL.Core.Storage;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Test.S3;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// <c>/_blob/{table}/{column}?k.…</c> serves a file column kept in local storage: the bytes
    /// the row's pointer names, to a caller signed in with the application cookie (an
    /// <c>&lt;img&gt;</c> sends no bearer header), over the real read pipeline (in-memory SQLite).
    /// A caller the tenant filter or the column read policy keeps from the row or the column gets
    /// the same 404 an absent row does, as on <c>_fileDownload</c>.
    /// </summary>
    [Collection(ErrorSinkLoggerCollection.Name)]
    public sealed class BifrostBlobFileColumnTests : IAsyncLifetime
    {
        private static readonly byte[] Png =
            new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }
                .Concat(Enumerable.Range(0, 64).Select(i => (byte)i)).ToArray();
        private static readonly byte[] OtherPng = Png.Concat(new byte[] { 1, 2, 3 }).ToArray();

        private readonly string _bucket = Path.Join(Path.GetTempPath(), $"bifrost-blob-files-{Guid.NewGuid():N}");
        private S3ListingRealDbHarness _harness = null!;

        public async ValueTask InitializeAsync()
        {
            Directory.CreateDirectory(Path.Join(_bucket, "people", "photo"));
            await File.WriteAllBytesAsync(Path.Join(_bucket, "people", "photo", "1.png"), Png);
            await File.WriteAllBytesAsync(Path.Join(_bucket, "people", "photo", "2.png"), OtherPng);

            var storage = $"bucket:{_bucket};provider:local";
            _harness = await S3ListingRealDbHarness.StartAsync(nameof(BifrostBlobFileColumnTests), new[]
            {
                "main.people { tenant-filter: tenant_id; policy-actions: read; policy-read-deny: photo; policy-read-deny-roles: contractor }",
                $"main.people.photo {{ storage: `{storage}`; file: `type:image;maxSize:1048576;accept:image/*` }}",
            }, new[]
            {
                "CREATE TABLE people (id INTEGER PRIMARY KEY, tenant_id INTEGER NOT NULL, name TEXT, photo TEXT)",
                $"INSERT INTO people VALUES (1, 1, 'ann', '{Pointer("people/photo/1.png", Png.Length)}')",
                $"INSERT INTO people VALUES (2, 2, 'bob', '{Pointer("people/photo/2.png", OtherPng.Length)}')",
                "INSERT INTO people VALUES (3, 1, 'cat', NULL)",
                $"INSERT INTO people VALUES (4, 1, 'dan', '{Pointer("people/photo/gone.png", 10)}')",
                "INSERT INTO people VALUES (5, 1, 'eve', 'not a pointer')",
                "INSERT INTO people VALUES (6, 1, 'fay', '{}')",
                // A pointer that understates the object's size (the column is writable).
                $"INSERT INTO people VALUES (7, 1, 'gus', '{Pointer("people/photo/1.png", 1)}')",
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _harness.DisposeAsync();
            if (Directory.Exists(_bucket))
                Directory.Delete(_bucket, recursive: true);
        }

        private static string Pointer(string key, long size) => new FileMetadata
        {
            FileKey = key,
            ContentType = "image/png",
            Size = size,
            BucketName = "ignored",
            ProviderType = "local",
            UploadedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        }.ToJson();

        private static ClaimsPrincipal CookieUser(string id, string tenant, params string[] roles)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, id),
                new(LocalAuthClaims.Tenant, tenant),
            };
            claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        }

        private async Task<(int Status, byte[] Body, IHeaderDictionary Headers)> RequestAsync(
            ClaimsPrincipal? user, string path, string query, Action<BifrostBlobOptions>? configure = null)
        {
            var options = new BifrostBlobOptions();
            configure?.Invoke(options);
            var middleware = new BifrostBlobMiddleware(_ => Task.CompletedTask, options, requiresAuth: true);
            var context = new DefaultHttpContext { RequestServices = _harness.Services };
            if (user is not null) context.User = user;
            context.Request.Method = "GET";
            context.Request.Path = path;
            context.Request.QueryString = new QueryString(query);
            context.Response.Body = new MemoryStream();

            await middleware.InvokeAsync(context);

            context.Response.Body.Seek(0, SeekOrigin.Begin);
            using var buffer = new MemoryStream();
            await context.Response.Body.CopyToAsync(buffer);
            return (context.Response.StatusCode, buffer.ToArray(), context.Response.Headers);
        }

        [Fact]
        public async Task A_cookie_caller_who_may_read_the_row_and_column_gets_the_stored_bytes_inline()
        {
            var (status, body, headers) = await RequestAsync(CookieUser("ann", "1"), "/_blob/people/photo", "?k.id=1");

            status.Should().Be(200);
            body.Should().Equal(Png, "the object the pointer names, not the pointer");
            headers.ContentType.ToString().Should().Be("image/png");
            headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
            headers.ContentDisposition.ToString().Should().StartWith("inline;");
        }

        [Fact]
        public async Task A_cache_busting_parameter_beside_the_key_is_ignored()
        {
            var (status, body, _) = await RequestAsync(CookieUser("ann", "1"), "/_blob/people/photo", "?k.id=1&v=people%2Fphoto%2F1.png");

            status.Should().Be(200);
            body.Should().Equal(Png);
        }

        [Theory]
        [InlineData("2")]   // another tenant's row: the tenant filter scopes it away
        [InlineData("3")]   // NULL pointer: no file
        [InlineData("4")]   // the pointer names an object the bucket no longer holds
        [InlineData("5")]   // a corrupt pointer
        [InlineData("6")]   // a pointer with no object key
        [InlineData("99")]  // no such row
        public async Task Every_row_without_a_file_the_caller_may_read_answers_the_same_404(string id)
        {
            var (status, body, _) = await RequestAsync(CookieUser("ann", "1"), "/_blob/people/photo", $"?k.id={id}");

            status.Should().Be(404);
            System.Text.Encoding.UTF8.GetString(body).Should().Be("Not found.");
        }

        [Fact]
        public async Task A_caller_the_column_policy_denies_gets_the_same_404()
        {
            var (status, body, _) = await RequestAsync(CookieUser("carl", "1", "contractor"), "/_blob/people/photo", "?k.id=1");

            status.Should().Be(404);
            System.Text.Encoding.UTF8.GetString(body).Should().Be("Not found.");
        }

        [Fact]
        public async Task An_anonymous_caller_is_refused_when_the_endpoint_requires_sign_in()
        {
            var (status, _, _) = await RequestAsync(null, "/_blob/people/photo", "?k.id=1");

            status.Should().Be(401);
        }

        [Fact]
        public async Task A_column_that_is_not_a_file_column_is_not_served()
        {
            var (status, _, _) = await RequestAsync(CookieUser("ann", "1"), "/_blob/people/name", "?k.id=1");

            status.Should().Be(404);
        }

        [Fact]
        public async Task File_columns_are_not_served_when_the_host_turns_them_off()
        {
            var (status, _, _) = await RequestAsync(CookieUser("ann", "1"), "/_blob/people/photo", "?k.id=1",
                o => o.ServeFileColumns = false);

            status.Should().Be(404);
        }

        [Fact]
        public async Task A_file_over_the_byte_cap_is_an_explicit_413()
        {
            var (status, body, _) = await RequestAsync(CookieUser("ann", "1"), "/_blob/people/photo", "?k.id=1",
                o => o.MaxBlobBytes = Png.Length - 1);

            status.Should().Be(413);
            body.Should().NotEqual(Png);
        }

        [Fact]
        public async Task A_pointer_that_understates_the_size_is_still_held_to_the_cap()
        {
            var (status, body, _) = await RequestAsync(CookieUser("ann", "1"), "/_blob/people/photo", "?k.id=7",
                o => o.MaxBlobBytes = Png.Length - 1);

            status.Should().Be(413, "the read stops one byte past the cap, whatever Size the pointer records");
            body.Should().NotEqual(Png);
        }
    }
}
