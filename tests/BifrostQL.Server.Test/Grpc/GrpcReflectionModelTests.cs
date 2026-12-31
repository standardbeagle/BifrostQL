using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Server.Grpc;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Server.Test.SchemaReload;
using BifrostQL.TestDb;
using FluentAssertions;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Reflection.V1Alpha;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GrpcMetadata = Grpc.Core.Metadata;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// Server reflection describes the model the caller's data calls run on: the caller's profile
    /// applies, and so does the schema as it is loaded now. What it describes is always a part of
    /// the mapped contract, with the same field numbers.
    /// </summary>
    public sealed class GrpcReflectionModelTests
    {
        private const string Curated = "curated";
        private const string Keyless = "keyless";

        private static readonly string[] BaseRules = { "*.customers { grpc-write: enabled }" };

        // Lower-case names give the same GraphQL and RPC names on both engines.
        private static readonly string[] SeedSql =
        {
            "CREATE TABLE customers (id int NOT NULL PRIMARY KEY, email varchar(100) NULL, name varchar(100) NOT NULL)",
            "CREATE TABLE order_items (id int NOT NULL PRIMARY KEY, sku varchar(20) NOT NULL)",
            "INSERT INTO customers (id, email, name) VALUES (1, 'ada@example.test', 'Ada')",
            "INSERT INTO order_items (id, sku) VALUES (1, 'A-1')",
        };

        private static readonly BifrostProfile[] Profiles =
        {
            new()
            {
                Name = Curated,
                Metadata = new[] { "*.customers.email { visibility: hidden }", "*.order_items { visibility: hidden }" },
            },
            new() { Name = Keyless, Metadata = new[] { "*.customers.id { visibility: hidden }" } },
        };

        private static readonly string[] CustomerReads = { "Getcustomers", "Listcustomers", "Streamcustomers" };
        private static readonly string[] CustomerWrites = { "Insertcustomers", "Updatecustomers", "Deletecustomers" };
        private static readonly string[] OrderItemReads = { "Getorder_items", "Listorder_items", "Streamorder_items" };

        private static GrpcMetadata Caller(string? profile = null)
            => GrpcRealDbHarness.Identity("u1", roles: "member", profile: profile);

        private static string Schema(TestEngine engine) => engine == TestEngine.Postgres ? "public" : "dbo";

        private static async Task<GrpcRealDbHarness> StartAsync(TestEngine engine, IMetadataSource? source = null)
        {
            Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
            return await GrpcRealDbHarness.StartOnEngineAsync(engine, "grpc reflection model",
                source is null ? BaseRules : Array.Empty<string>(), SeedSql, new GrpcWireOptions { EnableWrites = true },
                source is null ? null : new[] { source }, Profiles);
        }

        private static async Task ReloadAsync(GrpcRealDbHarness harness)
            => (await harness.Services.GetRequiredService<IBifrostSchemaReloader>()
                .ReloadAsync(GrpcRealDbHarness.EndpointPath)).Succeeded.Should().BeTrue();

        /// <summary>The generated file as reflection answers it on an open stream.</summary>
        private static async Task<FileDescriptorProto> AskAsync(
            AsyncDuplexStreamingCall<ServerReflectionRequest, ServerReflectionResponse> stream)
        {
            await stream.RequestStream.WriteAsync(
                new ServerReflectionRequest { FileContainingSymbol = "bifrostql.BifrostQuery" });
            (await stream.ResponseStream.MoveNext()).Should().BeTrue();
            return stream.ResponseStream.Current.FileDescriptorResponse.FileDescriptorProto
                .Select(FileDescriptorProto.Parser.ParseFrom)
                .Single(f => f.Name == "bifrostql.proto");
        }

        private static async Task<FileDescriptorProto> DescribeAsync(GrpcRealDbHarness harness, GrpcMetadata caller)
        {
            using var stream = new ServerReflection.ServerReflectionClient(harness.Channel).ServerReflectionInfo(caller);
            var file = await AskAsync(stream);
            await stream.RequestStream.CompleteAsync();
            return file;
        }

        private static IEnumerable<string> Methods(FileDescriptorProto file)
            => file.Service.Single().Method.Select(m => m.Name);

        private static Dictionary<string, int> Fields(FileDescriptorProto file, string message)
            => file.MessageType.Single(m => m.Name == message).Field.ToDictionary(f => f.Name, f => f.Number);

        /// <summary>Every described field is a field of the mapped contract, under the same number.</summary>
        private static void ShouldBePartOf(FileDescriptorProto file, GrpcContract mapped)
        {
            foreach (var message in file.MessageType)
                Fields(file, message.Name).Should().BeSubsetOf(
                    mapped.Messages.Single(m => m.Name == message.Name).Fields.ToDictionary(f => f.Name, f => f.Number),
                    $"{message.Name} is decoded by the mapped numbers");
        }

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        public async Task Reflection_describes_the_callers_profile_model(TestEngine engine)
        {
            await using var harness = await StartAsync(engine);
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);

            // Control: without the profile both tables and every column are described.
            var open = await DescribeAsync(harness, Caller());
            Methods(open).Should().BeEquivalentTo(CustomerReads.Concat(CustomerWrites).Concat(OrderItemReads));
            Fields(open, "customersRow").Keys.Should().BeEquivalentTo("id", "email", "name");

            var curated = await DescribeAsync(harness, Caller(Curated));
            Methods(curated).Should().BeEquivalentTo(CustomerReads.Concat(CustomerWrites));
            curated.MessageType.Select(m => m.Name).Should().NotContain(n => n.Contains("order_items"));
            Fields(curated, "customersRow").Keys.Should().BeEquivalentTo("id", "name");
            Fields(curated, "InsertcustomersRequest").Keys.Should().BeEquivalentTo("id", "name");
            Fields(curated, "UpdatecustomersRequest").Keys.Should().BeEquivalentTo("id", "name");
            ShouldBePartOf(curated, harness.Contract);

            // The data calls run on the same model.
            (await client.ListAsync("customers", Caller(Curated))).Single().Keys.Should().BeEquivalentTo("id", "name");
            var hidden = () => client.ListAsync("order_items", Caller(Curated));
            (await hidden.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unimplemented);
        }

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        public async Task An_open_reflection_stream_describes_the_reloaded_model(TestEngine engine)
        {
            var customers = $"{Schema(engine)}.customers";
            var source = new SwitchableMetadataSource
            {
                Tables = new Dictionary<string, IDictionary<string, object?>>
                {
                    [customers] = new Dictionary<string, object?> { ["grpc-write"] = "enabled" },
                },
            };
            await using var harness = await StartAsync(engine, source);
            using var stream = new ServerReflection.ServerReflectionClient(harness.Channel).ServerReflectionInfo(Caller());

            var before = await AskAsync(stream);
            Methods(before).Should().BeEquivalentTo(CustomerReads.Concat(CustomerWrites).Concat(OrderItemReads));
            Fields(before, "customersRow").Keys.Should().BeEquivalentTo("id", "email", "name");

            // The reload denies a column and a table, and withdraws the write opt-in.
            source.Tables = new Dictionary<string, IDictionary<string, object?>>
            {
                [customers] = new Dictionary<string, object?>
                {
                    ["policy-actions"] = "read,create,update,delete", ["policy-read-deny"] = "email",
                },
                [$"{Schema(engine)}.order_items"] = new Dictionary<string, object?> { ["policy-actions"] = "create" },
            };
            await ReloadAsync(harness);

            var after = await AskAsync(stream);
            Methods(after).Should().BeEquivalentTo(CustomerReads);
            Fields(after, "customersRow").Keys.Should().BeEquivalentTo("id", "name");
            ShouldBePartOf(after, harness.Contract);

            // A new stream answers the same.
            (await DescribeAsync(harness, Caller())).Should().Be(after);
            await stream.RequestStream.CompleteAsync();
        }

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        public async Task A_caller_who_may_not_see_the_key_is_described_no_method_addressed_by_it(TestEngine engine)
        {
            await using var harness = await StartAsync(engine);

            var file = await DescribeAsync(harness, Caller(Keyless));

            Methods(file).Should().BeEquivalentTo(
                new[] { "Listcustomers", "Streamcustomers", "Insertcustomers" }.Concat(OrderItemReads));
            Fields(file, "customersRow").Keys.Should().BeEquivalentTo("email", "name");
            ShouldBePartOf(file, harness.Contract);
        }

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        public async Task A_write_to_a_table_the_profile_hides_answers_like_a_missing_method(TestEngine engine)
        {
            var source = new SwitchableMetadataSource
            {
                Tables = new Dictionary<string, IDictionary<string, object?>>
                {
                    [$"{Schema(engine)}.order_items"] = new Dictionary<string, object?> { ["grpc-write"] = "enabled" },
                },
            };
            await using var harness = await StartAsync(engine, source);
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);

            var refused = () => client.InsertAsync("order_items",
                new Dictionary<string, object?> { ["id"] = 2, ["sku"] = "B-2" }, Caller(Curated));
            (await refused.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.Unimplemented);

            (await client.InsertAsync("order_items",
                new Dictionary<string, object?> { ["id"] = 3, ["sku"] = "C-3" }, Caller())).AffectedRows.Should().Be(1);
            (await client.ListAsync("order_items", Caller(), orderBy: "id")).Select(r => r["sku"]).Should().Equal("A-1", "C-3");
        }
    }
}
