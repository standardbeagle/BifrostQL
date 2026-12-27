using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Grpc;
using BifrostQL.Server.Test.SchemaReload;
using FluentAssertions;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// A gRPC read that a schema reload overtook (compiled against the model the endpoint served
    /// when the call started, refused because a reload swapped models before it ran) answers
    /// UNAVAILABLE with the fixed reload text, the status gRPC clients retry, on both a List and
    /// a row-addressed Get; the same call sent again is served. Before the fix the untagged
    /// refusal fell to INTERNAL.
    /// </summary>
    public sealed class GrpcStraddledReloadTests : IAsyncLifetime
    {
        private GrpcRealDbHarness _harness = null!;
        private GrpcWireTestClient _client = null!;
        private ReloadBeforeReadExecutor _reads = null!;

        public async ValueTask InitializeAsync()
        {
            _harness = await GrpcRealDbHarness.StartAsync(
                nameof(GrpcStraddledReloadTests), Array.Empty<string>(), new[]
                {
                    "DROP TABLE IF EXISTS widgets",
                    "CREATE TABLE widgets (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
                    "INSERT INTO widgets(id, name) VALUES (1,'first'),(2,'second')",
                },
                configureServices: ReloadBeforeReadExecutor.Decorate);
            _client = new GrpcWireTestClient(_harness.Invoker, _harness.Contract);
            _reads = _harness.Services.GetRequiredService<ReloadBeforeReadExecutor>();
        }

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static Metadata User() => GrpcRealDbHarness.Identity("u1", roles: "member");

        [Fact]
        public async Task A_list_a_reload_overtook_answers_unavailable_and_the_retry_is_served()
        {
            _reads.Arm();
            var stale = await Assert.ThrowsAsync<RpcException>(() => _client.ListAsync("widgets", User()));

            _reads.Reloads.Should().Be(1, "the reload really landed between compilation and execution");
            stale.StatusCode.Should().Be(StatusCode.Unavailable, "a retryable status, not INTERNAL");
            stale.Status.Detail.Should().Be(QueryIntentExecutor.StaleModelMessage);

            var rows = await _client.ListAsync("widgets", User());
            rows.Select(r => r["name"]).Should().BeEquivalentTo(new object[] { "first", "second" });
        }

        [Fact]
        public async Task A_get_a_reload_overtook_answers_unavailable_not_not_found()
        {
            _reads.Arm();
            var stale = await Assert.ThrowsAsync<RpcException>(
                () => _client.GetAsync("widgets", new Dictionary<string, object?> { ["id"] = 1 }, User()));

            stale.StatusCode.Should().Be(StatusCode.Unavailable);
            stale.Status.Detail.Should().Be(QueryIntentExecutor.StaleModelMessage);

            var row = await _client.GetAsync("widgets", new Dictionary<string, object?> { ["id"] = 1 }, User());
            row!["name"].Should().Be("first");
        }
    }
}
