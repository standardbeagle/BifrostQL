using BifrostQL.Server.Grpc;
using FluentAssertions;
using Grpc.Core;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// A gRPC write carries its operation id as <c>idempotency-key</c> metadata (#89). Before, the
    /// adapter read no metadata into the write, so a retried Insert ran twice on a table that
    /// records operation ids, and a table requiring one could not be written over gRPC at all.
    /// </summary>
    public sealed class GrpcOperationIdTests : IAsyncLifetime
    {
        private static readonly string[] MetadataRules =
        {
            ":root { operation-id-store: main.operation_ids }",
            "*.operation_ids { visibility: hidden }",
            "*.ledger { operation-id: optional; grpc-write: enabled }",
        };

        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS ledger",
            "DROP TABLE IF EXISTS operation_ids",
            "CREATE TABLE ledger (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL)",
            """
            CREATE TABLE operation_ids (
                tenant TEXT NOT NULL, caller TEXT NOT NULL, operation_id TEXT NOT NULL, field_name TEXT NOT NULL,
                table_name TEXT NOT NULL, action TEXT NOT NULL, target_key TEXT NOT NULL,
                input_hash TEXT NOT NULL, result TEXT NULL, created_at TEXT NOT NULL,
                PRIMARY KEY (tenant, caller, operation_id, field_name)
            )
            """,
        };

        private GrpcRealDbHarness _harness = null!;
        private GrpcWireTestClient _client = null!;

        public async ValueTask InitializeAsync()
        {
            _harness = await GrpcRealDbHarness.StartAsync(
                nameof(GrpcOperationIdTests), MetadataRules, SeedSql, new GrpcWireOptions { EnableWrites = true });
            _client = new GrpcWireTestClient(_harness.Invoker, _harness.Contract);
        }

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static Metadata User(params string[] idempotencyKeys)
        {
            var metadata = GrpcRealDbHarness.Identity("u1", roles: "member");
            foreach (var key in idempotencyKeys)
                metadata.Add(GrpcOperationIdMetadata.Key, key);
            return metadata;
        }

        private Task<long> LedgerRows() => _harness.ScalarAsync<long>("SELECT COUNT(*) FROM ledger");

        [Fact]
        public async Task Insert_retried_with_the_same_idempotency_key_writes_one_row_and_returns_the_recorded_key()
        {
            var columns = new Dictionary<string, object?> { ["name"] = "once" };

            var first = await _client.InsertAsync("ledger", columns, User("op-1"));
            var retried = await _client.InsertAsync("ledger", columns, User("op-1"));

            (await LedgerRows()).Should().Be(1, "a retry with the same key replays instead of inserting again");
            retried.ReturnedKey.Should().Be(first.ReturnedKey).And.NotBeNullOrEmpty();
            retried.AffectedRows.Should().Be(first.AffectedRows);
        }

        [Fact]
        public async Task Insert_without_a_key_still_writes_each_time()
        {
            // Control: the table records ids only for writes that carry one.
            var columns = new Dictionary<string, object?> { ["name"] = "twice" };

            await _client.InsertAsync("ledger", columns, User());
            await _client.InsertAsync("ledger", columns, User());

            (await LedgerRows()).Should().Be(2);
        }

        [Fact]
        public async Task Same_key_on_a_different_write_is_already_exists_and_writes_nothing()
        {
            await _client.InsertAsync("ledger", new Dictionary<string, object?> { ["name"] = "first" }, User("op-2"));

            var status = await StatusOf(() => _client.InsertAsync(
                "ledger", new Dictionary<string, object?> { ["name"] = "second" }, User("op-2")));

            status.StatusCode.Should().Be(StatusCode.AlreadyExists);
            status.Detail.Should().StartWith("OPERATION_ID_REUSED").And.NotContain("ledger");
            (await LedgerRows()).Should().Be(1);
        }

        [Theory]
        [InlineData(" ")]
        [InlineData("too-long")]
        public async Task Blank_or_over_long_key_is_invalid_argument_not_internal(string key)
        {
            if (key == "too-long")
                key = new string('k', 201);

            var status = await StatusOf(() => _client.InsertAsync(
                "ledger", new Dictionary<string, object?> { ["name"] = "refused" }, User(key)));

            status.StatusCode.Should().Be(StatusCode.InvalidArgument);
            status.Detail.Should().Be("A value in the request is not valid.");
            (await LedgerRows()).Should().Be(0);
        }

        [Fact]
        public async Task Repeated_key_is_invalid_argument_and_writes_nothing()
        {
            var status = await StatusOf(() => _client.InsertAsync(
                "ledger", new Dictionary<string, object?> { ["name"] = "refused" }, User("op-a", "op-b")));

            status.StatusCode.Should().Be(StatusCode.InvalidArgument);
            status.Detail.Should().Be(GrpcOperationIdMetadata.MultipleValuesMessage);
            (await LedgerRows()).Should().Be(0);
        }

        private static async Task<Status> StatusOf(Func<Task> call)
        {
            var ex = await Assert.ThrowsAsync<RpcException>(call);
            return ex.Status;
        }
    }
}
