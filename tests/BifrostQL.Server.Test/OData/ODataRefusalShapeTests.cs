using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.OData;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BifrostQL.Server.Test.OData
{
    /// <summary>
    /// Two refusals answered with the wrong shape. A <c>$filter</c> or <c>$orderby</c> on a masked
    /// column (<c>deny-mode: null</c>: selectable, read as null, never a predicate) answered
    /// <c>404 "The requested entity set was not found."</c> for an entity set the caller had just
    /// read, and a key predicate (<c>widgets(1)</c>) answered <c>501</c>. Both are the caller's
    /// request to change, so both are a <c>400 BadRequest</c> whose text names no column.
    /// </summary>
    public sealed class ODataRefusalShapeTests
    {
        private static readonly string[] Seed =
        {
            "CREATE TABLE Widgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL, secret TEXT);",
            "INSERT INTO Widgets(id, name, secret) VALUES (1, 'alpha', 'ada'), (2, 'beta', 'bob');",
        };

        private static readonly string[] Metadata =
        {
            "main.Widgets { policy-actions: read; policy-read-deny: secret; deny-mode: null }",
        };

        [Fact]
        public async Task The_masked_column_reads_as_null_and_its_set_resolves()
        {
            // Control: the set is visible and the column is in it, masked to null, so a refusal of a
            // predicate on it can never be told apart from "the set does not exist".
            await using var harness = await ODataRealDbHarness.StartAsync("mask-control", Metadata, Seed);

            var (status, body) = await Run(harness, "/widgets", "?$select=id,secret");

            status.Should().Be(200, body);
            JsonDocument.Parse(body).RootElement.GetProperty("value").EnumerateArray()
                .Select(r => r.GetProperty("secret").ValueKind).Should().AllBeEquivalentTo(JsonValueKind.Null);
        }

        [Theory]
        [InlineData("?$filter=secret eq 'ada'")]
        [InlineData("?$filter=name eq 'alpha' or secret ne null")]
        [InlineData("?$orderby=secret desc")]
        public async Task A_predicate_on_a_masked_column_is_a_400_that_names_no_column(string query)
        {
            await using var harness = await ODataRealDbHarness.StartAsync("mask-predicate", Metadata, Seed);

            var (status, body) = await Run(harness, "/widgets", query);

            status.Should().Be(400, body);
            var error = JsonDocument.Parse(body).RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("BadRequest");
            error.GetProperty("message").GetString().Should().Be(
                "A $filter or $orderby term uses a property this identity may not filter or sort on.");
            body.Should().NotContain("secret").And.NotContain("entity set").And.NotContain("ada");
        }

        [Theory]
        [InlineData("/widgets(1)")]
        [InlineData("/widgets(id=1)")]
        [InlineData("/widgets/name")]
        public async Task A_key_or_navigation_path_is_a_400_that_steers_to_filter(string path)
        {
            await using var harness = await ODataRealDbHarness.StartAsync("key-path", Metadata, Seed);

            var (status, body) = await Run(harness, path);

            status.Should().Be(400, body);
            var error = JsonDocument.Parse(body).RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("BadRequest");
            error.GetProperty("message").GetString().Should().Be(
                "Only entity-set collection reads are supported; address one entity with $filter, e.g. Orders?$filter=id eq 1.");
        }

        [Fact]
        public async Task A_key_path_on_a_set_that_does_not_exist_answers_byte_for_byte_the_same()
        {
            // The shape check runs before the set is resolved, so it is no existence oracle.
            await using var harness = await ODataRealDbHarness.StartAsync("key-oracle", Metadata, Seed);

            var real = await Run(harness, "/widgets(1)");
            var absent = await Run(harness, "/no_such_set(1)");

            absent.Status.Should().Be(real.Status);
            absent.Body.Should().Be(real.Body);
        }

        private static async Task<(int Status, string Body)> Run(ODataRealDbHarness harness, string path, string queryString = "")
        {
            var opts = new ODataOptions { Endpoint = ODataRealDbHarness.EndpointPath };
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
            return (ctx.Response.StatusCode, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
        }
    }
}
