using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Resp;
using BifrostQL.Testing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using static BifrostQL.Server.Test.Resp.RespFakes;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// The RESP read commands (GET, MGET, EXISTS, TYPE, HGETALL, HGET, SCAN) at their handlers, against the
    /// rows of <see cref="FakeReadExecutor"/>. Every case states the whole reply and every read handed to the
    /// pipeline, so "never executes" is a case without a read. A row of another tenant (users:3, widgets 3 and
    /// 5) must answer exactly like a missing one, and nothing the pipeline left out may come back.
    /// </summary>
    public sealed class RespReadCommandTests
    {
        /// <summary>
        /// Commands of one session, divided by <c>|</c>. For SCAN the cursor <c>next</c> is the one the last
        /// reply gave, and <c>at:3</c> one the server signed for this caller at that key. In a reply a cursor
        /// that is not the end reads <c>more</c>.
        /// </summary>
        private sealed record Case(string Name, string Commands, string Expected)
        {
            public int Tenant { get; init; } = 1;
            public bool Resp3 { get; init; }
            public Func<IDbModel> Model { get; init; } = BuildModel;
        }

        private static readonly Case[] Cases =
        [
            // GET: one row as JSON, read by its whole key under the session's identity.
            new("Get_SinglePk", "GET users:1", """
                reply[0] = ${"id":1,"name":"alice","tenant_id":1}
                read[0] = dbo.users(id,name,tenant_id) where id _eq 1L limit 1 as {tenantId: 1}
                """),
            new("Get_MissingKey", "GET users:999", """
                reply[0] = $nil
                read[0] = dbo.users(id,name,tenant_id) where id _eq 999L limit 1 as {tenantId: 1}
                """),
            new("Get_RowInAnotherTenant", "GET users:3", """
                reply[0] = $nil
                read[0] = dbo.users(id,name,tenant_id) where id _eq 3L limit 1 as {tenantId: 1}
                """),
            // GET answered the RESP2 nil even after HELLO 3.
            new("Get_Resp3Session", "GET users:999 | GET users:3 | GET users:1", """
                reply[0] = _
                reply[1] = _
                reply[2] = ${"id":1,"name":"alice","tenant_id":1}
                read[0] = dbo.users(id,name,tenant_id) where id _eq 999L limit 1 as {tenantId: 1}
                read[1] = dbo.users(id,name,tenant_id) where id _eq 3L limit 1 as {tenantId: 1}
                read[2] = dbo.users(id,name,tenant_id) where id _eq 1L limit 1 as {tenantId: 1}
                """) { Resp3 = true },
            new("Get_CompositePk_ResolvesInSchemaOrder", "GET order_items:10:2", """
                reply[0] = ${"order_id":10,"line_no":2,"sku":"widget"}
                read[0] = dbo.order_items(order_id,line_no,sku) where (order_id _eq 10L and line_no _eq 2L) limit 1 as {tenantId: 1}
                """),
            // A lookup by the first key column alone would have "worked".
            new("Get_CompositePk_WrongArity", "GET order_items:10", "reply[0] = -ERR key 'order_items:10' supplies 1 value segment(s) but 2 are expected"),
            new("Get_WrongArgumentCount", "GET", "reply[0] = -ERR wrong number of arguments for 'get' command"),
            new("Get_UnknownTable", "GET ghosts:1", "reply[0] = -ERR unknown table 'ghosts'"),
            new("Get_UnparseablePkSegment", "GET users:not-a-number", "reply[0] = -ERR value 'not-a-number' is not valid for key segment 1"),

            // Two schemas hold a table "users". A shared name is refused, never guessed: SET and DEL parse
            // keys the same way. A table the caller may not read counts as absent, also for this.
            new("Get_AmbiguousTableName", "GET users:1",
                "reply[0] = -ERR table name 'users' is ambiguous: more than one table matches; give the tables distinct names to address them over RESP")
                { Model = () => ModelOf(Users("sales"), Users("audit")) },
            new("Get_SharedNameWhereNeitherTableIsReadable", "GET users:1 | GET ghosts:1", """
                reply[0] = -ERR unknown table 'users'
                reply[1] = -ERR unknown table 'ghosts'
                """) { Model = () => ModelOf(Denied(Users("sales")), Denied(Users("audit"))) },
            new("Get_SharedNameWhereOnlyOneTableIsReadable", "GET users:1", """
                reply[0] = ${"id":1,"name":"alice"}
                read[0] = sales.users(id,name) where id _eq 1L limit 1 as {tenantId: 1}
                """) { Model = () => ModelOf(Denied(Users("audit")), Users("sales")) },
            // Grouped by the bare name, both keys were read from the first key's table.
            new("MGet_SameDbNameInTwoSchemas", "MGET sales_users:1 audit_users:2", """
                reply[0] = *[${"id":1,"name":"alice"}, ${"id":2,"name":"bob"}]
                read[0] = sales.users(id,name) where id _eq 1L limit 1 as {tenantId: 1}
                read[1] = audit.users(id,name) where id _eq 2L limit 1 as {tenantId: 1}
                """) { Model = () => ModelOf(Users("sales", "sales_users"), Users("audit", "audit_users")) },

            // MGET: one read per table, every position answered with its own key's row.
            new("MGet_MixedHitsAndMisses", "MGET users:1 users:999 users:2", """
                reply[0] = *[${"id":1,"name":"alice","tenant_id":1}, $nil, ${"id":2,"name":"bob","tenant_id":1}]
                read[0] = dbo.users(id,name,tenant_id) where id _in [1L, 999L, 2L] limit 3 as {tenantId: 1}
                """),
            new("MGet_Resp3Session", "MGET users:1 users:999 users:3", """
                reply[0] = *[${"id":1,"name":"alice","tenant_id":1}, _, _]
                read[0] = dbo.users(id,name,tenant_id) where id _in [1L, 999L, 3L] limit 3 as {tenantId: 1}
                """) { Resp3 = true },
            new("MGet_KeysAcrossTables", "MGET users:1 users:2 order_items:10:2", """
                reply[0] = *[${"id":1,"name":"alice","tenant_id":1}, ${"id":2,"name":"bob","tenant_id":1}, ${"order_id":10,"line_no":2,"sku":"widget"}]
                read[0] = dbo.users(id,name,tenant_id) where id _in [1L, 2L] limit 2 as {tenantId: 1}
                read[1] = dbo.order_items(order_id,line_no,sku) where (order_id _eq 10L and line_no _eq 2L) limit 1 as {tenantId: 1}
                """),
            // The rows come back in the order they are stored in, 1 and 2.
            new("MGet_IntentReturnsRowsOutOfOrder", "MGET users:2 users:1", """
                reply[0] = *[${"id":2,"name":"bob","tenant_id":1}, ${"id":1,"name":"alice","tenant_id":1}]
                read[0] = dbo.users(id,name,tenant_id) where id _in [2L, 1L] limit 2 as {tenantId: 1}
                """),
            new("MGet_DuplicateKeys", "MGET users:1 users:2 users:1", """
                reply[0] = *[${"id":1,"name":"alice","tenant_id":1}, ${"id":2,"name":"bob","tenant_id":1}, ${"id":1,"name":"alice","tenant_id":1}]
                read[0] = dbo.users(id,name,tenant_id) where id _in [1L, 2L] limit 2 as {tenantId: 1}
                """),
            // One read per key took ten round trips for ten keys.
            new("MGet_CompositePkKeys", "MGET order_items:10:2 order_items:10:1 order_items:99:9", """
                reply[0] = *[${"order_id":10,"line_no":2,"sku":"widget"}, ${"order_id":10,"line_no":1,"sku":"gadget"}, $nil]
                read[0] = dbo.order_items(order_id,line_no,sku) where ((order_id _eq 10L and line_no _eq 2L) or (order_id _eq 10L and line_no _eq 1L) or (order_id _eq 99L and line_no _eq 9L)) limit 3 as {tenantId: 1}
                """),
            // A visible row was missed when the key's scale was not the stored one.
            new("DecimalPk_GetAndMget", "GET prices:1.0 | MGET prices:1.0 prices:2.5", """
                reply[0] = ${"id":1,"label":"cheap"}
                reply[1] = *[${"id":1,"label":"cheap"}, ${"id":2.50,"label":"fair"}]
                read[0] = dbo.prices(id,label) where id _eq 1.0m limit 1 as {tenantId: 1}
                read[1] = dbo.prices(id,label) where id _in [1.0m, 2.5m] limit 2 as {tenantId: 1}
                """),

            new("Exists_CountsOnlyVisibleRows", "EXISTS users:1 users:3 users:999", """
                reply[0] = :1
                read[0] = dbo.users(id,name,tenant_id) where id _in [1L, 3L, 999L] limit 3 as {tenantId: 1}
                """),
            new("Type_VisibleRow", "TYPE users:1 | TYPE users:999 | TYPE users:3", """
                reply[0] = +string
                reply[1] = +none
                reply[2] = +none
                read[0] = dbo.users(id,name,tenant_id) where id _eq 1L limit 1 as {tenantId: 1}
                read[1] = dbo.users(id,name,tenant_id) where id _eq 999L limit 1 as {tenantId: 1}
                read[2] = dbo.users(id,name,tenant_id) where id _eq 3L limit 1 as {tenantId: 1}
                """),

            // HGETALL: the returned columns in schema order, a map in RESP3 and a flat array in RESP2.
            new("HGetAll_Resp3", "HGETALL users:1 | HGETALL users:3", """
                reply[0] = %{$id: $1, $name: $alice, $tenant_id: $1}
                reply[1] = %{}
                read[0] = dbo.users(id,name,tenant_id) where id _eq 1L limit 1 as {tenantId: 1}
                read[1] = dbo.users(id,name,tenant_id) where id _eq 3L limit 1 as {tenantId: 1}
                """) { Resp3 = true },
            new("HGetAll_Resp2", "HGETALL users:1 | HGETALL users:999 | HGETALL users:3", """
                reply[0] = *[$id, $1, $name, $alice, $tenant_id, $1]
                reply[1] = *[]
                reply[2] = *[]
                read[0] = dbo.users(id,name,tenant_id) where id _eq 1L limit 1 as {tenantId: 1}
                read[1] = dbo.users(id,name,tenant_id) where id _eq 999L limit 1 as {tenantId: 1}
                read[2] = dbo.users(id,name,tenant_id) where id _eq 3L limit 1 as {tenantId: 1}
                """),
            new("HGetAll_CompositePk", "HGETALL order_items:10:2", """
                reply[0] = *[$order_id, $10, $line_no, $2, $sku, $widget]
                read[0] = dbo.order_items(order_id,line_no,sku) where (order_id _eq 10L and line_no _eq 2L) limit 1 as {tenantId: 1}
                """),
            // The pipeline returned no secret_note and a masked ssn. The model still knows both, so a column
            // added back from it, or an answer other than the unknown field's, would tell.
            new("HGetAll_OmitsPipelineDroppedColumn", "HGETALL accounts:1", """
                reply[0] = *[$id, $1, $holder, $acme, $ssn, $***]
                read[0] = dbo.accounts(id,holder,ssn,secret_note) where id _eq 1L limit 1 as {tenantId: 1}
                """),
            new("HGet_DeniedColumn", "HGET accounts:1 secret_note | HGET accounts:1 no_such_field | HGET accounts:1 ssn", """
                reply[0] = $nil
                reply[1] = $nil
                reply[2] = $***
                read[0] = dbo.accounts(id,holder,ssn,secret_note) where id _eq 1L limit 1 as {tenantId: 1}
                read[1] = dbo.accounts(id,holder,ssn,secret_note) where id _eq 1L limit 1 as {tenantId: 1}
                read[2] = dbo.accounts(id,holder,ssn,secret_note) where id _eq 1L limit 1 as {tenantId: 1}
                """),
            new("HGet_VisibleColumn", "HGET users:1 name | HGET users:999 name | HGET users:3 name", """
                reply[0] = $alice
                reply[1] = $nil
                reply[2] = $nil
                read[0] = dbo.users(id,name,tenant_id) where id _eq 1L limit 1 as {tenantId: 1}
                read[1] = dbo.users(id,name,tenant_id) where id _eq 999L limit 1 as {tenantId: 1}
                read[2] = dbo.users(id,name,tenant_id) where id _eq 3L limit 1 as {tenantId: 1}
                """),
            new("HGet_Resp3_MissingRow", "HGET users:999 name", """
                reply[0] = _
                read[0] = dbo.users(id,name,tenant_id) where id _eq 999L limit 1 as {tenantId: 1}
                """) { Resp3 = true },
            new("HGet_CompositePk", "HGET order_items:10:2 sku", """
                reply[0] = $widget
                read[0] = dbo.order_items(order_id,line_no,sku) where (order_id _eq 10L and line_no _eq 2L) limit 1 as {tenantId: 1}
                """),
            // One read for all fields; each entry is what HGET answers for it, in the order asked.
            new("HMGet_FieldsInTheOrderAsked", "HMGET accounts:1 ssn secret_note no_such_field holder holder", """
                reply[0] = *[$***, $nil, $nil, $acme, $acme]
                read[0] = dbo.accounts(id,holder,ssn,secret_note) where id _eq 1L limit 1 as {tenantId: 1}
                """),
            new("HMGet_MissingAndHiddenRow", "HMGET users:999 id name | HMGET users:3 id name", """
                reply[0] = *[$nil, $nil]
                reply[1] = *[$nil, $nil]
                read[0] = dbo.users(id,name,tenant_id) where id _eq 999L limit 1 as {tenantId: 1}
                read[1] = dbo.users(id,name,tenant_id) where id _eq 3L limit 1 as {tenantId: 1}
                """),
            new("HMGet_WrongArgumentCount", "HMGET users:1", "reply[0] = -ERR wrong number of arguments for 'hmget' command"),
            new("HGetAll_WrongArgumentCount", "HGETALL", "reply[0] = -ERR wrong number of arguments for 'hgetall' command"),
            new("HGet_WrongArgumentCount", "HGET users:1", "reply[0] = -ERR wrong number of arguments for 'hget' command"),
            // The field is not the key's missing second segment.
            new("HGet_MalformedKey", "HGET order_items:10 sku", "reply[0] = -ERR key 'order_items:10' supplies 1 value segment(s) but 2 are expected"),

            // SCAN: pages of keys in key order, only the key columns read, and one row more than the page
            // to know whether another follows.
            new("Scan_SinglePk", "SCAN 0 MATCH widgets:* COUNT 2 | SCAN next MATCH widgets:* COUNT 2", """
                reply[0] = *[more, *[$widgets:1, $widgets:2]]
                reply[1] = *[$0, *[$widgets:4]]
                read[0] = dbo.widgets(id) by id_asc limit 3 as {tenantId: 1}
                read[1] = dbo.widgets(id) where id _gt 2L by id_asc limit 3 as {tenantId: 1}
                """),
            // The cursor carries every key column, not the first alone.
            new("Scan_CompositePk", "SCAN 0 MATCH parts:* COUNT 2 | SCAN next MATCH parts:* COUNT 2", """
                reply[0] = *[more, *[$parts:eu:1, $parts:us:1]]
                reply[1] = *[$0, *[$parts:us:2]]
                read[0] = dbo.parts(region,part_no) by region_asc,part_no_asc limit 3 as {tenantId: 1}
                read[1] = dbo.parts(region,part_no) where (region _gt "us" or (region _eq "us" and part_no _gt 1L)) by region_asc,part_no_asc limit 3 as {tenantId: 1}
                """),
            new("Scan_AnotherTenant", "SCAN 0 MATCH widgets:*", """
                reply[0] = *[$0, *[$widgets:3, $widgets:5]]
                read[0] = dbo.widgets(id) by id_asc limit 11 as {tenantId: 2}
                """) { Tenant = 2 },
            // A cursor sets where to start and never what may be seen: 3 is another tenant's row.
            new("Scan_CursorInAnotherTenantsRange", "SCAN at:3 MATCH widgets:* COUNT 10 | SCAN at:0 MATCH widgets:* COUNT 10", """
                reply[0] = *[$0, *[$widgets:4]]
                reply[1] = *[$0, *[$widgets:1, $widgets:2, $widgets:4]]
                read[0] = dbo.widgets(id) where id _gt 3L by id_asc limit 11 as {tenantId: 1}
                read[1] = dbo.widgets(id) where id _gt 0L by id_asc limit 11 as {tenantId: 1}
                """),
            new("Scan_Count_IsClamped", "SCAN 0 MATCH widgets:* COUNT 999999", """
                reply[0] = *[$0, *[$widgets:1, $widgets:2, $widgets:4]]
                read[0] = dbo.widgets(id) by id_asc limit 1001 as {tenantId: 1}
                """),
            new("Scan_TypeArgument_IsIgnored", "SCAN 0 MATCH widgets:* TYPE string", """
                reply[0] = *[$0, *[$widgets:1, $widgets:2, $widgets:4]]
                read[0] = dbo.widgets(id) by id_asc limit 11 as {tenantId: 1}
                """),
            new("Scan_NonPositiveCount", "SCAN 0 MATCH widgets:* COUNT 0", "reply[0] = -ERR syntax error"),
            // No room for the row that tells a last page. A loaded model never has this ceiling.
            new("Scan_UnderARowCeilingOfOne", "SCAN 0 MATCH widgets:*", "reply[0] = -ERR SCAN needs a row ceiling of at least 2 to page") { Model = CeilingOfOne },
            // GET refused the shared name while SCAN paged the first table that has it.
            new("Scan_AmbiguousTableName", "SCAN 0 MATCH users:*",
                "reply[0] = -ERR table name 'users' is ambiguous: more than one table matches; give the tables distinct names to address them over RESP")
                { Model = () => ModelOf(Users("sales"), Users("audit")) },
            new("Scan_UnknownTable", "SCAN 0 MATCH ghosts:*", "reply[0] = -ERR unknown table 'ghosts'"),
            new("Scan_PartialGlobPattern", "SCAN 0 MATCH widgets:1*", "reply[0] = -ERR unsupported MATCH pattern 'widgets:1*'; only <table>:* is supported"),
            new("Scan_MissingMatch", "SCAN 0", "reply[0] = -ERR SCAN requires MATCH <table>:*"),
            new("Scan_MalformedCursor", "SCAN not-a-real-cursor MATCH widgets:*", "reply[0] = -ERR invalid cursor"),
            new("Scan_NoArguments", "SCAN", "reply[0] = -ERR wrong number of arguments for 'scan' command"),
        ];

        private static readonly IRespCommandHandler[] Handlers =
        [
            new RespGetCommandHandler(), new RespMGetCommandHandler(), new RespExistsCommandHandler(), new RespTypeCommandHandler(),
            new RespHGetAllCommandHandler(), new RespHGetCommandHandler(), new RespHMGetCommandHandler(), new RespScanCommandHandler(),
        ];

        public static TheoryData<string> CaseNames => new(Cases.Select(c => c.Name));

        [Theory]
        [MemberData(nameof(CaseNames))]
        public async Task A_read_command_replies_and_reads_as_expected(string name)
        {
            var c = Cases.Single(x => x.Name == name);
            var executor = new FakeReadExecutor(c.Model());
            var session = new RespSession(1);
            session.Authenticate(new Dictionary<string, object?> { ["tenantId"] = c.Tenant });
            if (c.Resp3)
                session.Protocol = RespProtocol.Resp3;
            var services = Services(executor);
            var facts = new Facts();
            var next = "";

            foreach (var (command, i) in c.Commands.Split(" | ").Select((x, i) => (x, i)))
            {
                var arguments = command.Split(' ');
                if (arguments is ["SCAN", "next", ..])
                    arguments[1] = next;
                else if (arguments is ["SCAN", ['a', 't', ':', .. var key], ..])
                    arguments[1] = session.ScanCursors.Issue([key],
                        new RespScanBinding("dbo.widgets", "widgets:*", ProtocolIdentityFingerprint.Of(session.UserContext)), DateTimeOffset.UtcNow);

                var reply = await Handlers.Single(h => h.Name == arguments[0])
                    .HandleAsync(new RespCommandContext(arguments, session, services, null), CancellationToken.None);

                var text = Text(reply);
                if (arguments[0] == "SCAN" && reply is RespArray { Items: [RespBulkString cursor, ..] } && Text(cursor) != "$0")
                {
                    next = Text(cursor)[1..];
                    text = text.Replace(Text(cursor), "more", StringComparison.Ordinal);
                }
                facts.AddText($"reply[{i}]", text);
            }

            for (var i = 0; i < executor.Intents.Count; i++)
                facts.AddText($"read[{i}]", FakeReadExecutor.Text(executor.Intents[i]));
            facts.Verify(c.Expected);
        }

        [Theory]
        [InlineData("GET users:1")]
        [InlineData("MGET users:1")]
        [InlineData("EXISTS users:1")]
        [InlineData("TYPE users:1")]
        [InlineData("HGETALL users:1")]
        [InlineData("HGET users:1 name")]
        [InlineData("SCAN 0 MATCH widgets:*")]
        public async Task Before_AUTH_a_read_command_is_refused_on_the_wire(string command)
        {
            var executor = new FakeReadExecutor(BuildModel());
            var options = new RespWireOptions { RequireAuthentication = true, AllowCleartextAuth = true };
            await using var fixture = await RespFixture.StartAsync(new FakeRespCredentialStore(), Services(executor), options, Handlers);

            await fixture.Client.SendCommandAsync(command.Split(' '));

            Assert.Equal(RespValue.Err(RespProtocol.NoAuthError), await fixture.Client.ReadReplyAsync());
            Assert.Empty(executor.Intents);
        }

        private static ServiceProvider Services(FakeReadExecutor executor) => new ServiceCollection()
            .AddSingleton<IQueryIntentExecutor>(executor)
            .AddSingleton(new RespScanCursorPolicy(TimeSpan.FromMinutes(10)))
            .BuildServiceProvider();

        private static IDbTable Users(string schema, string graphQlName = "users") =>
            FakeTable("users", schema, graphQlName, Col("id", "int", 1, pk: true), Col("name", "varchar", 2));

        /// <summary>A table that only an administrator may read.</summary>
        private static IDbTable Denied(IDbTable table)
        {
            table.GetMetadataValue(MetadataKeys.Policy.Default).Returns("deny");
            return table;
        }

        private static IDbModel CeilingOfOne()
        {
            var model = BuildModel();
            model.GetMetadataValue(MetadataKeys.Model.MaxQueryRows).Returns("1");
            return model;
        }
    }
}
