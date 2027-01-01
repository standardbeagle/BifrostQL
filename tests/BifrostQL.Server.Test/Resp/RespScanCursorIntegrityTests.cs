using System.Globalization;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BifrostQL.Server.Test.Resp.RespFakes;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// A SCAN cursor resumes only the iteration it was issued for. It is a number naming a position
    /// the server holds for ONE connection, so a client cannot write a position of its own, page one
    /// table and swap in another, or use another connection's or principal's cursor. Containment of
    /// the ROWS never depends on it — the transformer pipeline ANDs tenant, soft-delete and policy
    /// predicates onto every page regardless.
    ///
    /// <para>An unknown, foreign, mismatched or expired cursor produces ONE outcome, refused
    /// EXPLICITLY — treating it as "start from the top" would turn it into a silent full re-scan.</para>
    /// </summary>
    public sealed class RespScanCursorIntegrityTests
    {
        [Fact]
        public async Task A_hand_minted_cursor_is_refused_and_executes_nothing()
        {
            var (executor, services) = Arrange();

            // The old cursor format: Base64 of a JSON array of primary-key segments. Anyone can
            // write one, which is the whole finding.
            var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes("[\"3\"]"));

            var reply = await Handle(services, "SCAN", forged, "MATCH", "widgets:*");

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("cursor");
            executor.Intents.Should().BeEmpty(
                "an unauthenticated cursor must be refused before anything is executed — and refused "
                + "explicitly, never silently restarted from the top");
        }

        [Fact]
        public async Task A_number_the_connection_was_never_given_is_refused_and_executes_nothing()
        {
            var (executor, services) = Arrange();

            var page = await ScanOnceAsync(services, RespProtocol.ScanStartCursor, count: "2");
            var other = (long.Parse(page.Cursor, CultureInfo.InvariantCulture) ^ 1).ToString(CultureInfo.InvariantCulture);
            executor.Intents.Clear();

            var reply = await Handle(services, "SCAN", other, "MATCH", "widgets:*");

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("cursor");
            executor.Intents.Should().BeEmpty();
        }

        [Fact]
        public async Task A_cursor_from_another_connection_is_refused_even_for_the_same_identity()
        {
            var (executor, services) = Arrange();
            var page = await ScanOnceAsync(services, RespProtocol.ScanStartCursor, count: "2");
            executor.Intents.Clear();

            var second = new RespSession(2);
            second.Authenticate(new Dictionary<string, object?> { ["tenantId"] = 1 });
            Session = second;

            var reply = await Handle(services, "SCAN", page.Cursor, "MATCH", "widgets:*");

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("cursor");
            executor.Intents.Should().BeEmpty();
        }

        [Fact]
        public async Task RESET_drops_the_connections_cursors()
        {
            var (_, services) = Arrange();
            var page = await ScanOnceAsync(services, RespProtocol.ScanStartCursor, count: "2");

            Session.Reset();
            Session.Authenticate(new Dictionary<string, object?> { ["tenantId"] = 1 });

            (await Handle(services, "SCAN", page.Cursor, "MATCH", "widgets:*")).Should().BeOfType<RespError>();
            Session.ScanCursors.Count.Should().Be(0);
        }

        [Fact]
        public async Task A_page_can_be_sent_again()
        {
            var (_, services) = Arrange();
            var first = await ScanOnceAsync(services, RespProtocol.ScanStartCursor, count: "1");

            var second = await ScanOnceAsync(services, first.Cursor, count: "1");
            var again = await ScanOnceAsync(services, first.Cursor, count: "1");

            again.Keys.Should().Equal(second.Keys);
        }

        [Fact]
        public void A_connection_holds_a_bounded_number_of_positions_and_drops_the_oldest()
        {
            var cursors = new RespScanCursors();
            var binding = new RespScanBinding("main.widgets", "widgets:*", "who");
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            var issued = Enumerable.Range(0, RespScanCursors.MaxCursors + 1)
                .Select(i => cursors.Issue(new[] { i.ToString(CultureInfo.InvariantCulture) }, binding, now))
                .ToList();

            cursors.Count.Should().Be(RespScanCursors.MaxCursors);
            cursors.TryResume(issued[0], binding, now, TimeSpan.FromMinutes(1), out _).Should().BeFalse();
            cursors.TryResume(issued[1], binding, now, TimeSpan.FromMinutes(1), out _).Should().BeTrue();
            cursors.TryResume(issued[^1], binding, now, TimeSpan.FromMinutes(1), out _).Should().BeTrue();
        }

        [Fact]
        public async Task A_cursor_replayed_against_another_table_is_refused()
        {
            var (executor, services) = Arrange();

            var page = await ScanOnceAsync(services, RespProtocol.ScanStartCursor, count: "2");
            executor.Intents.Clear();

            // Same caller, same cursor, different table — and deliberately a table with the SAME
            // primary-key shape, so the segment-arity check cannot refuse it first and stand in for
            // the guard under test. Only the binding kept with the position can catch this.
            var reply = await Handle(services, "SCAN", page.Cursor, "MATCH", "gadgets:*");

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("cursor");
            executor.Intents.Should().BeEmpty();
        }

        [Fact]
        public async Task A_cursor_replayed_by_another_identity_is_refused()
        {
            var (_, services) = Arrange();
            var page = await ScanOnceAsync(services, RespProtocol.ScanStartCursor, count: "2");

            // The same connection, re-authenticated as a different principal, presents the first
            // caller's cursor. The identity fingerprint is part of what the cursor was issued for.
            Session.Authenticate(new Dictionary<string, object?> { ["tenantId"] = 2 });

            var reply = await Handle(services, "SCAN", page.Cursor, "MATCH", "widgets:*");

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("cursor");
        }

        [Fact]
        public async Task An_expired_cursor_is_refused_exactly_like_a_forged_one()
        {
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var (_, services) = Arrange(() => now, ttl: TimeSpan.FromMinutes(10));

            var page = await ScanOnceAsync(services, RespProtocol.ScanStartCursor, count: "2");

            // Authentic, but stale. Same refusal as a forgery: no oracle separating "expired" from
            // "never valid".
            now += TimeSpan.FromMinutes(11);

            var reply = await Handle(services, "SCAN", page.Cursor, "MATCH", "widgets:*");

            reply.Should().BeOfType<RespError>().Which.Message.Should().Contain("cursor");
        }

        [Fact]
        public async Task A_cursor_the_server_issued_still_resumes_the_iteration()
        {
            // The guard must not break paging: the whole visible set is still enumerated across
            // pages, with no duplicate and no omission.
            var (_, services) = Arrange();

            var keys = new List<string>();
            var cursor = RespProtocol.ScanStartCursor;
            do
            {
                var page = await ScanOnceAsync(services, cursor, count: "2");
                keys.AddRange(page.Keys);
                cursor = page.Cursor;
            } while (cursor != RespProtocol.ScanStartCursor);

            keys.Should().Equal("widgets:1", "widgets:2", "widgets:4");
        }

        // ---- fixtures --------------------------------------------------------

        private static (FakeReadExecutor Executor, IServiceProvider Services) Arrange(
            Func<DateTimeOffset>? clock = null, TimeSpan? ttl = null)
        {
            var executor = new FakeReadExecutor(BuildModel());
            var services = new ServiceCollection()
                .AddSingleton<IQueryIntentExecutor>(executor)
                .AddSingleton(new RespScanCursorPolicy(ttl ?? TimeSpan.FromMinutes(10), clock))
                .BuildServiceProvider();
            Session = new RespSession(1);
            Session.Authenticate(new Dictionary<string, object?> { ["tenantId"] = 1 });
            return (executor, services);
        }

        private static RespSession Session = new(0);

        private static IDbModel BuildModel()
        {
            var widgets = FakeTable("widgets",
                Col("id", "int", 1, pk: true),
                Col("name", "varchar", 2),
                Col("tenant_id", "int", 3));

            // Same PK shape as widgets on purpose — see the cross-table test.
            var gadgets = FakeTable("gadgets",
                Col("id", "int", 1, pk: true),
                Col("name", "varchar", 2),
                Col("tenant_id", "int", 3));

            return ModelOf(widgets, gadgets);
        }

        private readonly record struct ScanPage(string Cursor, IReadOnlyList<string> Keys);

        private static async Task<ScanPage> ScanOnceAsync(IServiceProvider services, string cursor, string count)
        {
            var reply = await Handle(services, "SCAN", cursor, "MATCH", "widgets:*", "COUNT", count);
            var items = reply.Should().BeOfType<RespArray>().Subject.Items!;
            var next = Encoding.UTF8.GetString(((RespBulkString)items[0]).Value!);
            var keys = ((RespArray)items[1]).Items!
                .Select(k => Encoding.UTF8.GetString(((RespBulkString)k).Value!)).ToList();
            return new ScanPage(next, keys);
        }

        private static Task<RespValue> Handle(IServiceProvider services, params string[] arguments) =>
            new RespScanCommandHandler().HandleAsync(
                new RespCommandContext(arguments, Session, services, null), CancellationToken.None);

    }
}
