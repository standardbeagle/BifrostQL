using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.OData;
using BifrostQL.Server.Test.SchemaReload;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BifrostQL.Server.Test.OData
{
    /// <summary>
    /// An OData read that a real schema reload overtook (built against the model the endpoint
    /// served when it started, refused because a reload swapped models before it ran) answers
    /// 503 SchemaReloaded with <c>Retry-After: 1</c> and the fixed reload text, and the same
    /// request sent again is served, without the header. The 503 mapping itself is pinned by
    /// ODataMiddlewareTests with a synthetic refusal; this drives a real reload end to end and
    /// pins the header, which the 503 lacked: a 503 without Retry-After leaves an HTTP client's
    /// retry policy to guess when to send it again.
    /// </summary>
    public sealed class ODataStraddledReloadTests : IAsyncLifetime
    {
        private StaleReadHost _host = null!;

        public async ValueTask InitializeAsync()
            => _host = await StaleReadHost.StartAsync(nameof(ODataStraddledReloadTests), Array.Empty<string>(), new[]
            {
                "CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
                "INSERT INTO widgets (id, name) VALUES (1, 'sprocket'), (2, 'gear')",
            });

        public async ValueTask DisposeAsync() => await _host.DisposeAsync();

        private async Task<(int Status, string? RetryAfter, string Body)> GetAsync(string path)
        {
            var options = new ODataOptions { Endpoint = StaleReadHost.EndpointPath };
            var authenticator = new ODataAuthenticator(BifrostAuthContextFactory.Instance, null);
            RequestDelegate next = _ => throw new InvalidOperationException("the OData endpoint terminates the request");
            var middleware = new ODataMiddleware(next, options, authenticator, _host.Reads, NullLogger<ODataMiddleware>.Instance);

            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = path;
            ctx.Response.Body = new MemoryStream();
            await middleware.InvokeAsync(ctx);
            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            return (ctx.Response.StatusCode, ctx.Response.Headers.RetryAfter.ToString() is { Length: > 0 } r ? r : null, body);
        }

        [Fact]
        public async Task A_read_a_reload_overtook_answers_503_retry_after_and_the_retry_is_served()
        {
            _host.Reads.Arm();
            var (status, retryAfter, body) = await GetAsync("/widgets");

            _host.Reads.Reloads.Should().Be(1, "the reload really landed between the model fetch and the read");
            status.Should().Be(503, body);
            retryAfter.Should().Be("1");
            using (var doc = JsonDocument.Parse(body))
            {
                var error = doc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be("SchemaReloaded");
                error.GetProperty("message").GetString().Should().Be(QueryIntentExecutor.StaleModelMessage);
            }
            body.Should().NotContain("value", "no rows ride along with the refusal");

            var (okStatus, okRetryAfter, okBody) = await GetAsync("/widgets");
            okStatus.Should().Be(200, okBody);
            okRetryAfter.Should().BeNull();
            using var ok = JsonDocument.Parse(okBody);
            ok.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("name").GetString())
                .Should().BeEquivalentTo("sprocket", "gear");
        }
    }
}
