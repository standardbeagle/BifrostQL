using System.Text.Json;
using BifrostQL.Server.OData;
using BifrostQL.Server.Test.Resp;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BifrostQL.Server.Test.OData
{
    /// <summary>
    /// OData over a real MySQL database whose key is BIGINT UNSIGNED. The column was advertised as
    /// <c>Edm.Int64</c>, so a <c>$filter</c> or key literal above long.MaxValue was refused with
    /// 400 "not an integer" and the row was unreachable. An unsigned 64-bit column is
    /// <c>Edm.Decimal</c>, the EDM type that holds its whole range.
    /// </summary>
    public sealed class ODataMySqlUnsignedTests
    {
        [Fact]
        public async Task Bigint_unsigned_filter_above_long_max_finds_its_row()
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
            await using var harness = await RespEngineDbHarness.StartAsync(TestEngine.MySql, "odata mysql unsigned", new[]
            {
                "CREATE TABLE big (k BIGINT UNSIGNED NOT NULL PRIMARY KEY, label VARCHAR(20) NOT NULL)",
                "INSERT INTO big (k, label) VALUES (0, 'zero'), (9223372036854775808, 'past'), (18446744073709551615, 'max')",
            });

            // An unsigned 64-bit integer has no fraction, and no declared decimal facets.
            var (_, _, metadata) = await Run(harness, "/$metadata");
            var key = System.Xml.Linq.XDocument.Parse(metadata).Descendants()
                .Single(e => e.Name.LocalName == "Property" && (string?)e.Attribute("Name") == "k");
            ((string?)key.Attribute("Scale")).Should().Be("0");

            var (status, _, body) = await Run(harness, "/big", "?$filter=k eq 18446744073709551615");
            status.Should().Be(200, body);
            Labels(body).Should().Equal("max");

            (status, _, body) = await Run(harness, "/big", "?$filter=k gt 9223372036854775807&$orderby=k");
            status.Should().Be(200, body);
            Labels(body).Should().Equal("past", "max");
        }

        private static async Task<(int Status, string ContentType, string Body)> Run(
            RespEngineDbHarness harness, string path, string queryString = "")
        {
            var opts = new ODataOptions { Endpoint = harness.EndpointPathValue };
            var authenticator = new ODataAuthenticator(BifrostAuthContextFactory.Instance, null);
            RequestDelegate next = _ => throw new InvalidOperationException("the OData endpoint terminates the request");
            var middleware = new ODataMiddleware(next, opts, authenticator, harness.Reads, NullLogger<ODataMiddleware>.Instance);

            var ctx = new DefaultHttpContext { User = ODataTestAuth.Principal() };
            ctx.Request.Method = "GET";
            ctx.Request.Path = path;
            if (queryString.Length > 0)
                ctx.Request.QueryString = new QueryString(queryString);
            ctx.Response.Body = new MemoryStream();

            await middleware.InvokeAsync(ctx);

            ctx.Response.Body.Seek(0, SeekOrigin.Begin);
            var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            return (ctx.Response.StatusCode, ctx.Response.ContentType ?? string.Empty, body);
        }

        private static IReadOnlyList<string?> Labels(string body)
            => JsonDocument.Parse(body).RootElement.GetProperty("value").EnumerateArray()
                .Select(r => r.GetProperty("label").GetString()).ToList();
    }
}
