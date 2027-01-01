using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Grpc;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// Criterion 1: the gRPC front door is opt-in (only present when <c>AddBifrostGrpc</c> is called),
    /// validates its port/TLS/stream configuration, and ABORTS STARTUP on a bad configuration or a
    /// descriptor-generation failure (fail-fast) rather than coming up half-configured or silently
    /// no-op. These exercise the startup guard directly.
    /// </summary>
    public class GrpcAdapterStartupTests
    {
        private static GrpcContractProvider ProviderFor(IDbModel model)
        {
            var executor = Substitute.For<IQueryIntentExecutor>();
            executor.GetModelAsync("/graphql").Returns(Task.FromResult(model));
            executor.GetModelAsync("/graphql", Arg.Any<IDictionary<string, object?>?>()).Returns(Task.FromResult(model));
            return new GrpcContractProvider(executor, new GrpcWireOptions { Endpoint = "/graphql" });
        }

        private static GrpcContractProvider AnyProvider() =>
            ProviderFor(Model(Table("Widgets", Col("id", "int", pk: true))));

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(70000)]
        public async Task Start_with_out_of_range_port_aborts(int port)
        {
            var adapter = new GrpcWireAdapter(new GrpcWireOptions { Port = port }, AnyProvider());

            var act = () => adapter.StartAsync(default);

            await act.Should().ThrowAsync<GrpcConfigurationException>().WithMessage("*port*");
        }

        [Fact]
        public async Task Start_with_non_positive_stream_bound_aborts()
        {
            var adapter = new GrpcWireAdapter(new GrpcWireOptions { MaxStreamRows = 0 }, AnyProvider());

            var act = () => adapter.StartAsync(default);

            await act.Should().ThrowAsync<GrpcConfigurationException>().WithMessage("*MaxStreamRows*");
        }

        [Fact]
        public async Task Start_requiring_tls_without_a_certificate_aborts()
        {
            var adapter = new GrpcWireAdapter(
                new GrpcWireOptions { RequireTls = true, TlsCertificatePath = null }, AnyProvider());

            var act = () => adapter.StartAsync(default);

            await act.Should().ThrowAsync<GrpcConfigurationException>().WithMessage("*TLS*");
        }

        [Fact]
        public async Task Start_requiring_tls_with_a_missing_certificate_file_aborts()
        {
            var adapter = new GrpcWireAdapter(
                new GrpcWireOptions { RequireTls = true, TlsCertificatePath = "/no/such/cert.pfx" }, AnyProvider());

            var act = () => adapter.StartAsync(default);

            await act.Should().ThrowAsync<GrpcConfigurationException>().WithMessage("*certificate*");
        }

        [Fact]
        public async Task Start_with_a_table_missing_a_primary_key_aborts_with_a_precise_diagnostic()
        {
            // Descriptor generation fails fast at startup: a Get RPC cannot identify a row with no PK.
            var provider = ProviderFor(Model(Table("Logs", Col("message", "varchar"))));
            var adapter = new GrpcWireAdapter(new GrpcWireOptions(), provider);

            var act = () => adapter.StartAsync(default);

            (await act.Should().ThrowAsync<GrpcSchemaException>())
                .WithMessage("*Logs*").WithMessage("*primary key*");
        }

        [Fact]
        public async Task Contract_provider_pins_field_numbers_across_full_and_filtered_projections()
        {
            // The full dispatch contract and an identity-filtered reflection projection must agree on
            // every field number, or a reflection-driven client mis-decodes the dispatch wire.
            var users = Table("Users",
                Col("aaa", "varchar"),           // sorts before the PK — the drift trap
                Col("id", "int", pk: true),
                Col("name", "varchar"));
            var provider = ProviderFor(Model(users));
            await provider.EnsureBuiltAsync(default);

            var full = provider.FullContract.Messages.Single(m => m.Name == "UsersRow");
            var filtered = (await provider.DescribeAsync(Admin())).File.Single().MessageType.Single(m => m.Name == "UsersRow");

            foreach (var name in new[] { "id", "name", "aaa" })
                filtered.Field.Single(f => f.Name == name).Number
                    .Should().Be(full.Fields.Single(f => f.Name == name).Number,
                        $"field '{name}' must keep its number in both projections");
        }

        [Fact]
        public async Task Start_with_writes_enabled_logs_a_startup_warning()
        {
            // Enabling the write surface is a posture change worth surfacing (criterion 1).
            var logger = new FakeLogger<GrpcWireAdapter>();
            var adapter = new GrpcWireAdapter(
                new GrpcWireOptions { EnableWrites = true }, AnyProvider(), logger);

            await adapter.StartAsync(default);

            logger.Collector.GetSnapshot().Should().Contain(r => r.Level == LogLevel.Warning && r.Message.Contains("WRITES ARE ENABLED"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Startup_log_never_says_that_authentication_or_writes_are_missing(bool enableWrites)
        {
            // Both work. The log said they were "unavailable until later slices" on every start.
            var logger = new FakeLogger<GrpcWireAdapter>();
            var adapter = new GrpcWireAdapter(
                new GrpcWireOptions { EnableWrites = enableWrites }, AnyProvider(), logger);

            await adapter.StartAsync(default);

            var messages = logger.Collector.GetSnapshot().Select(r => r.Message).ToList();
            messages.Should().Contain(m => m.Contains("gRPC front door ready"));
            messages.Should().NotContain(m => m.Contains("WITHOUT bearer identity") || m.Contains("unavailable") || m.Contains("slice"));
        }

        [Fact]
        public async Task Start_with_writes_disabled_logs_no_write_warning()
        {
            var logger = new FakeLogger<GrpcWireAdapter>();
            var adapter = new GrpcWireAdapter(new GrpcWireOptions(), AnyProvider(), logger);

            await adapter.StartAsync(default);

            logger.Collector.GetSnapshot().Should().NotContain(r => r.Message.Contains("WRITES ARE ENABLED"));
        }

        private static IDictionary<string, object?> Admin() =>
            new Dictionary<string, object?> { ["user_id"] = "u", ["roles"] = new[] { "admin" } };

        // ---- fixtures (mirror the schema-generator test helpers) ----

        private static IDbModel Model(params IDbTable[] tables)
        {
            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(tables);
            model.TryGetTableFromDbName(Arg.Any<string>(), Arg.Any<string>(), out Arg.Any<IDbTable?>()).Returns(call =>
            {
                call[2] = tables.SingleOrDefault(t => t.TableSchema == call.ArgAt<string>(0) && t.DbName == call.ArgAt<string>(1));
                return call[2] is not null;
            });
            return model;
        }

        private static IDbTable Table(string name, params ColumnDto[] columns)
        {
            var table = Substitute.For<IDbTable>();
            table.GraphQlName.Returns(name);
            table.DbName.Returns(name);
            table.TableSchema.Returns("dbo");
            table.Columns.Returns(columns);
            table.GetMetadataValue(MetadataKeys.Policy.Actions).Returns((string?)null);
            table.GetMetadataValue(MetadataKeys.Policy.ReadDeny).Returns((string?)null);
            return table;
        }

        private static ColumnDto Col(string name, string dataType, bool pk = false, bool nullable = false) => new()
        {
            ColumnName = name,
            GraphQlName = name,
            DataType = dataType,
            IsPrimaryKey = pk,
            IsNullable = nullable,
        };
    }
}
