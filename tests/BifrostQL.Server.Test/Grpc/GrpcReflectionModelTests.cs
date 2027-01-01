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
        private const string ReadOnly = "read-only";
        private const string ReadOnlyWidening = "read-only-widening";
        private const string Writing = "writing";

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
            new() { Name = ReadOnly, Metadata = new[] { "*.customers { grpc-write: disabled }" } },
            new() { Name = ReadOnlyWidening, Metadata = new[] { "*.customers { grpc-write: disabled }" }, AllowWidening = true },
            new()
            {
                Name = Writing,
                Metadata = new[] { "*.customers { grpc-write: enabled }", "*.order_items { grpc-write: enabled }" },
                AllowWidening = true,
            },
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

            // An export from the profile's model is the same file.
            var identity = new Dictionary<string, object?>
            {
                ["user_id"] = "u1", ["roles"] = new[] { "member" },
                [BifrostProfile.UserContextKey] = harness.Services.GetRequiredService<BifrostProfileRegistry>().Get(Curated),
            };
            var profileModel = await harness.Services.GetRequiredService<GrpcContractProvider>().GetModelAsync(identity);
            var export = GrpcSchemaGenerator.Generate(profileModel, GrpcFieldNumberManifest.Empty(), identity, includeWrites: true);
            FileDescriptorSet.Parser.ParseFrom(export.DescriptorSet).File.Single(f => f.Name == curated.Name).Should().Be(curated);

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

        /// <summary>Insert, Update and Delete of <c>customers</c>, each refused like a method that does not exist.</summary>
        private static async Task ShouldHaveNoWriteMethodsAsync(GrpcWireTestClient client, GrpcMetadata caller)
        {
            var writes = new Func<Task>[]
            {
                () => client.InsertAsync("customers", new Dictionary<string, object?> { ["id"] = 2, ["name"] = "Bo" }, caller),
                () => client.UpdateAsync("customers", new Dictionary<string, object?> { ["id"] = 1, ["name"] = "Bo" }, caller),
                () => client.DeleteAsync("customers", new Dictionary<string, object?> { ["id"] = 1 }, caller),
            };
            foreach (var write in writes)
            {
                var status = (await write.Should().ThrowAsync<RpcException>()).Which.Status;
                status.StatusCode.Should().Be(StatusCode.Unimplemented);
                status.Detail.Should().Be("Method is unimplemented.");
            }
        }

        [Theory]
        [InlineData(TestEngine.SqlServer, ReadOnly)]
        [InlineData(TestEngine.SqlServer, ReadOnlyWidening)]
        [InlineData(TestEngine.Postgres, ReadOnly)]
        [InlineData(TestEngine.Postgres, ReadOnlyWidening)]
        public async Task A_profile_without_grpc_write_has_no_write_methods(TestEngine engine, string profile)
        {
            await using var harness = await StartAsync(engine);
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);

            await ShouldHaveNoWriteMethodsAsync(client, Caller(profile));
            var described = await DescribeAsync(harness, Caller(profile));
            Methods(described).Should().BeEquivalentTo(CustomerReads.Concat(OrderItemReads));
            described.MessageType.Select(m => m.Name).Should().NotContain(n => n.StartsWith("Insert"));
            (await client.ListAsync("customers", Caller(profile))).Single()["name"].Should().Be("Ada");

            // Control: a caller without the profile is described the methods and can use each of them.
            Methods(await DescribeAsync(harness, Caller())).Should().Contain(CustomerWrites);
            (await client.InsertAsync("customers",
                new Dictionary<string, object?> { ["id"] = 3, ["name"] = "Cy" }, Caller())).AffectedRows.Should().Be(1);
            (await client.UpdateAsync("customers",
                new Dictionary<string, object?> { ["id"] = 3, ["name"] = "Di" }, Caller())).AffectedRows.Should().Be(1);
            (await client.DeleteAsync("customers",
                new Dictionary<string, object?> { ["id"] = 3 }, Caller())).AffectedRows.Should().Be(1);
        }

        [Theory]
        [InlineData(TestEngine.SqlServer)]
        [InlineData(TestEngine.Postgres)]
        public async Task A_profile_cannot_open_writes_the_endpoint_does_not_allow(TestEngine engine)
        {
            var source = new SwitchableMetadataSource
            {
                Tables = new Dictionary<string, IDictionary<string, object?>>
                {
                    [$"{Schema(engine)}.customers"] = new Dictionary<string, object?> { ["grpc-write"] = "enabled" },
                },
            };
            await using var harness = await StartAsync(engine, source);
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);

            // order_items is open in the profile only.
            Methods(await DescribeAsync(harness, Caller(Writing))).Should()
                .BeEquivalentTo(CustomerReads.Concat(CustomerWrites).Concat(OrderItemReads));

            // The endpoint withdraws customers too; its methods are mapped and the profile still names it.
            source.Tables = new Dictionary<string, IDictionary<string, object?>>();
            await ReloadAsync(harness);

            await ShouldHaveNoWriteMethodsAsync(client, Caller(Writing));
            Methods(await DescribeAsync(harness, Caller(Writing))).Should().BeEquivalentTo(CustomerReads.Concat(OrderItemReads));
        }

        [Fact]
        public async Task Callers_of_one_model_who_may_use_the_same_share_an_answer_until_a_reload()
        {
            var tables = Enumerable.Range(0, GrpcContractProvider.MaxDescribedPerModel + 1).ToList();
            await using var harness = await GrpcRealDbHarness.StartAsync("reflection-shared",
                tables.Select(i => $"*.t{i} {{ policy-actions: read[r{i}] }}").ToArray(),
                tables.Select(i => $"CREATE TABLE t{i} (id INTEGER NOT NULL PRIMARY KEY)").ToArray());
            var contracts = harness.Services.GetRequiredService<GrpcContractProvider>();
            Task<FileDescriptorSet> Describe(string user, int role) => contracts.DescribeAsync(
                new Dictionary<string, object?> { ["user_id"] = user, ["roles"] = new[] { $"r{role}" } });

            var first = await Describe("u1", 0);
            (await Describe("u2", 0)).Should().BeSameAs(first, "both callers see the same table");
            Methods(first.File.Single()).Should().BeEquivalentTo("Gett0", "Listt0", "Streamt0");

            // Another role gets its own answer, also past the number that is kept.
            foreach (var i in tables.Skip(1))
                Methods((await Describe("u1", i)).File.Single()).Should().BeEquivalentTo($"Gett{i}", $"Listt{i}", $"Streamt{i}");
            (await Describe("u1", 0)).Should().NotBeSameAs(first, "one view too many starts the collection over").And.Be(first);

            var before = await Describe("u1", 0);
            await harness.Exec("CREATE TABLE later (id INTEGER NOT NULL PRIMARY KEY)");
            await ReloadAsync(harness);
            (await Describe("u1", 0)).Should().NotBeSameAs(before, "a reload drops the kept answers").And.Be(before);
        }

        [Fact]
        public async Task A_denied_column_is_not_described_when_a_readable_ones_graphql_name_is_its_database_name()
        {
            await using var harness = await GrpcRealDbHarness.StartAsync("reflection-names",
                new[] { "*.people { policy-actions: read; policy-read-deny: first_name }" },
                new[] { "CREATE TABLE people (id INTEGER PRIMARY KEY, \"first-name\" TEXT NULL, first_name TEXT NULL)" });
            var names = harness.Contract.Messages.Single(m => m.Name == "peopleRow").Fields.Select(f => f.Name).ToList();
            names.Should().HaveCount(3).And.Contain("first_name", "the first column takes this GraphQL name");

            Fields(await DescribeAsync(harness, Caller()), "peopleRow").Keys.Should().BeEquivalentTo("id", "first_name");
        }

        [Fact]
        public async Task A_table_a_reload_gave_another_key_is_described_no_method_addressed_by_the_old_one()
        {
            await using var harness = await GrpcRealDbHarness.StartAsync("reflection-rekeyed", Array.Empty<string>(),
                new[] { "CREATE TABLE parts (id INTEGER NOT NULL PRIMARY KEY, code TEXT NOT NULL)" });
            Methods(await DescribeAsync(harness, Caller())).Should().BeEquivalentTo("Getparts", "Listparts", "Streamparts");

            await harness.Exec("DROP TABLE parts");
            await harness.Exec("CREATE TABLE parts (id INTEGER NOT NULL, code TEXT NOT NULL PRIMARY KEY)");
            await ReloadAsync(harness);

            Methods(await DescribeAsync(harness, Caller())).Should().BeEquivalentTo("Listparts", "Streamparts");
        }

        [Theory]
        [InlineData("Getcustomers")]
        [InlineData("Updatecustomers")]
        [InlineData("Deletecustomers")]
        public async Task A_request_without_the_key_names_it_only_to_a_caller_who_may_see_it(string method)
        {
            await using var harness = await GrpcRealDbHarness.StartAsync("reflection-key-" + method,
                new[]
                {
                    ":root { policy-admin-role: admin }",
                    "*.customers { grpc-write: enabled; policy-actions: read,update,delete; policy-read-deny: id }",
                },
                new[] { "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL)" },
                new GrpcWireOptions { EnableWrites = true });
            var client = new GrpcWireTestClient(harness.Invoker, harness.Contract);

            async Task<RpcException> SendAsync(string role) => await Assert.ThrowsAsync<RpcException>(
                () => client.RawUnaryAsync(method, Array.Empty<byte>(), GrpcRealDbHarness.Identity("u1", roles: role)));
            static string Everything(RpcException e)
                => e.Status.Detail + string.Concat(e.Trailers.Select(t => t.IsBinary
                    ? System.Text.Encoding.UTF8.GetString(t.ValueBytes) : t.Value));

            var member = await SendAsync("member");
            member.StatusCode.Should().Be(StatusCode.InvalidArgument);
            Everything(member).Should().Contain("A required primary-key field is missing.").And.NotContain("'id'");

            var admin = await SendAsync("admin");
            admin.StatusCode.Should().Be(StatusCode.InvalidArgument);
            Everything(admin).Should().Contain("'id'").And.Contain("Required primary-key field is missing.");
        }
    }
}
