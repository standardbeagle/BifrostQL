using BifrostQL.Server.Grpc;
using BifrostQL.Core.Model;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GrpcMetadata = Grpc.Core.Metadata;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// The gRPC contract (methods, message fields) is fixed when the routes are mapped, but the
    /// rules a read runs under are not: each read runs on the endpoint's live table. The methods
    /// were bound to the IDbTable of the model loaded at mapping time, so a schema reload that
    /// tightened metadata (here, database-sourced metadata that denies a column) reached GraphQL
    /// and every other front door but not gRPC, which kept answering under the startup rules until
    /// a restart.
    /// </summary>
    public sealed class GrpcSchemaReloadTests
    {
        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS documents",
            "CREATE TABLE documents (id INTEGER PRIMARY KEY, title TEXT NOT NULL, body TEXT NOT NULL)",
            "INSERT INTO documents(id, title, body) VALUES (1,'first','secret-1'),(2,'second','secret-2')",
        };

        private static GrpcMetadata User() => GrpcRealDbHarness.Identity("u1", roles: "member");

        [Fact]
        public async Task A_reload_that_denies_a_column_applies_to_the_next_grpc_read()
        {
            var source = new SwitchableMetadataSource();
            await using var harness = await GrpcRealDbHarness.StartAsync(
                "schema-reload-column", Array.Empty<string>(), SeedSql, metadataSources: new[] { source });
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);

            // Control: before the reload the column is readable, so its absence later is the reload's doing.
            var before = await client.ListAsync("documents", User(), orderBy: "id asc");
            before.Select(r => r["body"]).Should().Equal("secret-1", "secret-2");

            source.Tables = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase)
            {
                ["main.documents"] = new Dictionary<string, object?>
                {
                    ["policy-actions"] = "read",
                    ["policy-read-deny"] = "body",
                },
            };
            var result = await harness.Services.GetRequiredService<IBifrostSchemaReloader>()
                .ReloadAsync(GrpcRealDbHarness.EndpointPath);
            result.Succeeded.Should().BeTrue();
            result.Changed.Should().BeTrue("a metadata-only change is a change of the served model");

            var listed = await client.ListAsync("documents", User(), orderBy: "id asc");
            listed.Select(r => r["title"]).Should().Equal("first", "second");
            listed.Should().OnlyContain(r => !r.ContainsKey("body"), "the reloaded policy denies the column on List");

            var streamed = await client.StreamAsync("documents", User(), orderBy: "id asc");
            streamed.Should().OnlyContain(r => !r.ContainsKey("body"), "the reloaded policy denies the column on Stream");

            var got = await client.GetAsync("documents", new Dictionary<string, object?> { ["id"] = 1L }, User());
            got.Should().NotBeNull();
            got!.ContainsKey("body").Should().BeFalse("the reloaded policy denies the column on Get");
        }

        [Fact]
        public async Task A_reload_that_denies_the_table_refuses_the_next_grpc_read_like_a_missing_method()
        {
            var source = new SwitchableMetadataSource();
            await using var harness = await GrpcRealDbHarness.StartAsync(
                "schema-reload-table", Array.Empty<string>(), SeedSql, metadataSources: new[] { source });
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);
            (await client.ListAsync("documents", User())).Should().HaveCount(2);

            // policy-read-deny with no policy-actions: the evaluator denies the table wholesale.
            source.Tables = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase)
            {
                ["main.documents"] = new Dictionary<string, object?> { ["policy-read-deny"] = "body" },
            };
            (await harness.Services.GetRequiredService<IBifrostSchemaReloader>()
                .ReloadAsync(GrpcRealDbHarness.EndpointPath)).Succeeded.Should().BeTrue();

            var act = () => client.ListAsync("documents", User());
            var status = (await act.Should().ThrowAsync<RpcException>()).Which.Status;
            status.StatusCode.Should().Be(StatusCode.Unimplemented);
            status.Detail.Should().Be("Method is unimplemented.");
        }

        // The write methods are mapped once, for tables that carried 'grpc-write: enabled' at mapping
        // time. A reload that withdraws the opt-in must close Insert/Update/Delete on the next call,
        // like a method that was never registered, and must not write the row.
        [Fact]
        public async Task A_reload_that_withdraws_grpc_write_refuses_the_next_grpc_write_like_a_missing_method()
        {
            var source = new SwitchableMetadataSource
            {
                Tables = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["main.documents"] = new Dictionary<string, object?> { ["grpc-write"] = "enabled" },
                },
            };
            await using var harness = await GrpcRealDbHarness.StartAsync(
                "schema-reload-write", Array.Empty<string>(), SeedSql,
                new GrpcWireOptions { EnableWrites = true }, metadataSources: new[] { source });
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);

            // Control: the opt-in is live before the reload, so the refusal below is the reload's doing.
            (await client.UpdateAsync("documents",
                new Dictionary<string, object?> { ["id"] = 1L, ["title"] = "renamed" }, User()))
                .AffectedRows.Should().Be(1);

            source.Tables = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
            var reload = await harness.Services.GetRequiredService<IBifrostSchemaReloader>()
                .ReloadAsync(GrpcRealDbHarness.EndpointPath);
            reload.Succeeded.Should().BeTrue();
            reload.Changed.Should().BeTrue();

            var update = () => client.UpdateAsync("documents",
                new Dictionary<string, object?> { ["id"] = 2L, ["title"] = "written-after-revoke" }, User());
            var updateStatus = (await update.Should().ThrowAsync<RpcException>()).Which.Status;
            updateStatus.StatusCode.Should().Be(StatusCode.Unimplemented);
            updateStatus.Detail.Should().Be("Method is unimplemented.");

            var insert = () => client.InsertAsync("documents",
                new Dictionary<string, object?> { ["id"] = 3L, ["title"] = "t", ["body"] = "b" }, User());
            (await insert.Should().ThrowAsync<RpcException>()).Which.Status.StatusCode.Should().Be(StatusCode.Unimplemented);

            var delete = () => client.DeleteAsync("documents", new Dictionary<string, object?> { ["id"] = 1L }, User());
            (await delete.Should().ThrowAsync<RpcException>()).Which.Status.StatusCode.Should().Be(StatusCode.Unimplemented);

            var rows = await client.ListAsync("documents", User(), orderBy: "id asc");
            rows.Select(r => r["title"]).Should().Equal("renamed", "second");
        }

        /// <summary>Database-sourced metadata the test changes between loads, as a migration would.</summary>
        private sealed class SwitchableMetadataSource : IMetadataSource
        {
            public IDictionary<string, IDictionary<string, object?>> Tables { get; set; } =
                new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

            public int Priority => 100;

            public Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync()
                => Task.FromResult(Tables);
        }
    }
}
