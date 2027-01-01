using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Grpc;
using FluentAssertions;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// A write refused because of what the caller sent, or because of what is already stored,
    /// answers with a status that says so and a fixed text. It is not INTERNAL, which reads as a
    /// server fault, and it is not logged as an unhandled error.
    /// </summary>
    public sealed class GrpcRefusedWriteTests : IAsyncLifetime
    {
        private const string StoredRuleText = "The write breaks a rule the stored data must meet.";
        private const string ReadOnlyText = "The request sets a column that is read-only.";
        private const string PartialKeyText = "The request does not carry the whole primary key.";
        private const string InvalidValueText = "A value in the request is not valid.";

        private static readonly string[] MetadataRules =
        {
            "*.lines { grpc-write: enabled }",
            "*.tickets { grpc-write: enabled; state-column: status; initial-state: open; states: open, shipped; transitions: open->shipped }",
            "*.versioned { grpc-write: enabled; concurrency-token: version }",
            "*.notes { grpc-write: enabled }",
            "*.notes.title { maxlength: 5 }",
        };

        private static readonly string[] SeedSql =
        {
            "DROP TABLE IF EXISTS lines",
            "DROP TABLE IF EXISTS products",
            "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT NOT NULL)",
            "INSERT INTO products(id, name) VALUES (1,'pen')",
            "CREATE TABLE lines (id INTEGER PRIMARY KEY, product_id INTEGER NOT NULL REFERENCES products(id), quantity INTEGER NOT NULL CONSTRAINT quantity_positive CHECK (quantity > 0))",
            "INSERT INTO lines(id, product_id, quantity) VALUES (1,1,5)",
            "DROP TABLE IF EXISTS tickets",
            "CREATE TABLE tickets (id INTEGER PRIMARY KEY, status TEXT NOT NULL)",
            "INSERT INTO tickets(id, status) VALUES (1,'open'),(2,'shipped')",
            "DROP TABLE IF EXISTS versioned",
            "CREATE TABLE versioned (id INTEGER PRIMARY KEY, name TEXT NOT NULL, version DECIMAL(10,0) NOT NULL)",
            "INSERT INTO versioned(id, name, version) VALUES (1,'a',3)",
            "DROP TABLE IF EXISTS notes",
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL, body TEXT NOT NULL)",
            "INSERT INTO notes(id, title, body) VALUES (1,'tent','b')",
        };

        private readonly FakeLogCollector _log = new();
        private GrpcRealDbHarness _harness = null!;
        private GrpcWireTestClient _client = null!;

        public async ValueTask InitializeAsync()
        {
            _harness = await GrpcRealDbHarness.StartAsync(
                nameof(GrpcRefusedWriteTests), MetadataRules, SeedSql, new GrpcWireOptions { EnableWrites = true },
                configureServices: services => services.AddSingleton<ILoggerProvider>(new FakeLoggerProvider(_log)));
            _client = new GrpcWireTestClient(_harness.Invoker, _harness.Contract);
        }

        public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

        private static Metadata User() => GrpcRealDbHarness.Identity("u1", roles: "member");

        [Fact]
        public async Task A_write_that_names_a_missing_parent_is_failed_precondition()
        {
            var status = await RefusalOf(() => _client.InsertAsync("lines",
                new Dictionary<string, object?> { ["product_id"] = 999, ["quantity"] = 1 }, User()));

            status.Should().Be(new Status(StatusCode.FailedPrecondition, StoredRuleText));
            (await _harness.ScalarAsync<long>("SELECT count(*) FROM lines")).Should().Be(1);
        }

        [Fact]
        public async Task A_write_that_breaks_a_check_is_failed_precondition()
        {
            var status = await RefusalOf(() => _client.UpdateAsync("lines",
                new Dictionary<string, object?> { ["id"] = 1, ["quantity"] = -4 }, User()));

            status.Should().Be(new Status(StatusCode.FailedPrecondition, StoredRuleText));
            (await _harness.ScalarAsync<long>("SELECT quantity FROM lines WHERE id = 1")).Should().Be(5);
        }

        [Fact]
        public async Task A_state_transition_that_is_not_permitted_is_failed_precondition()
        {
            var status = await RefusalOf(() => _client.UpdateAsync("tickets",
                new Dictionary<string, object?> { ["id"] = 2, ["status"] = "open" }, User()));

            status.Should().Be(new Status(StatusCode.FailedPrecondition, StoredRuleText));

            // Control: the declared transition still runs.
            var moved = await _client.UpdateAsync("tickets",
                new Dictionary<string, object?> { ["id"] = 1, ["status"] = "shipped" }, User());
            moved.AffectedRows.Should().Be(1);
        }

        [Fact]
        public async Task A_concurrency_token_that_is_missing_or_unreadable_is_invalid_argument()
        {
            var missing = await RefusalOf(() => _client.UpdateAsync("versioned",
                new Dictionary<string, object?> { ["id"] = 1, ["name"] = "b" }, User()));
            var unreadable = await RefusalOf(() => _client.UpdateAsync("versioned",
                new Dictionary<string, object?> { ["id"] = 1, ["name"] = "b", ["version"] = "abc" }, User()));

            missing.Should().Be(new Status(StatusCode.InvalidArgument, InvalidValueText));
            unreadable.Should().Be(new Status(StatusCode.InvalidArgument, InvalidValueText));
        }

        [Fact]
        public async Task A_value_a_model_rule_or_a_required_column_refuses_is_invalid_argument()
        {
            var tooLong = await RefusalOf(() => _client.UpdateAsync("notes",
                new Dictionary<string, object?> { ["id"] = 1, ["title"] = "far too long" }, User()));
            var missing = await RefusalOf(() => _client.InsertAsync("notes",
                new Dictionary<string, object?> { ["title"] = "mug" }, User()));

            tooLong.Should().Be(new Status(StatusCode.InvalidArgument, InvalidValueText));
            missing.Should().Be(new Status(StatusCode.InvalidArgument, InvalidValueText));
            (await _harness.ScalarAsync<string>("SELECT title FROM notes WHERE id = 1")).Should().Be("tent");
        }

        [Theory]
        [InlineData(BifrostExecutionError.ForeignKeyViolationCode, StatusCode.FailedPrecondition, StoredRuleText)]
        [InlineData(BifrostExecutionError.CheckViolationCode, StatusCode.FailedPrecondition, StoredRuleText)]
        [InlineData(BifrostExecutionError.ExclusionViolationCode, StatusCode.FailedPrecondition, StoredRuleText)]
        [InlineData(BifrostExecutionError.ValidationFailedCode, StatusCode.FailedPrecondition, StoredRuleText)]
        [InlineData(BifrostExecutionError.ColumnReadOnlyCode, StatusCode.InvalidArgument, ReadOnlyText)]
        [InlineData(MutationArgumentBinder.PartialPrimaryKeyCode, StatusCode.InvalidArgument, PartialKeyText)]
        public void A_refusal_the_caller_caused_has_its_own_status_and_fixed_text(string code, StatusCode expected, string text)
        {
            var log = new FakeLogger();
            var refused = new BifrostExecutionError("'secret_table' refused 'secret_value' under 'secret_constraint'.")
            {
                ErrorCode = code,
                ConstraintName = "secret_constraint",
            };

            var status = GrpcStatusMapper.Map(refused, new GrpcStatusConditionTests.FakeServerCallContext(), log);

            status.Should().Be(new Status(expected, text));
            log.Collector.GetSnapshot().Should().OnlyContain(r => r.Level == LogLevel.Debug);
        }

        [Fact]
        public void A_refusal_the_model_declares_is_failed_precondition_without_its_code()
        {
            var refused = new BifrostExecutionError("The week is locked.") { ErrorCode = "WEEK_LOCKED", IsDeclaredRefusal = true };

            var status = GrpcStatusMapper.Map(refused, new GrpcStatusConditionTests.FakeServerCallContext(), new FakeLogger());

            status.Should().Be(new Status(StatusCode.FailedPrecondition, StoredRuleText));
        }

        [Fact]
        public void An_uncoded_error_stays_internal_and_logged_as_an_error()
        {
            var log = new FakeLogger();

            var status = GrpcStatusMapper.Map(
                new BifrostExecutionError("Something broke."), new GrpcStatusConditionTests.FakeServerCallContext(), log);

            status.StatusCode.Should().Be(StatusCode.Internal);
            log.Collector.GetSnapshot().Should().ContainSingle(r => r.Level == LogLevel.Error);
        }

        /// <summary>The status a refused write answers, after checking that nothing logged it as an error.</summary>
        private async Task<Status> RefusalOf(Func<Task> write)
        {
            var refused = await Assert.ThrowsAsync<RpcException>(write);
            _log.GetSnapshot().Where(r => r.Level >= LogLevel.Error).Select(r => r.Message).Should().BeEmpty();
            return refused.Status;
        }
    }
}
