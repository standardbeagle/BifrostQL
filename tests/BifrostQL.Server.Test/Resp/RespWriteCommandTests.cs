using System.Globalization;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Resp;
using BifrostQL.Testing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// Handler-level tests for the RESP slice-5 WRITE surface (SET/HSET/DEL). They prove, against a
    /// tenant-aware fake mutation executor that models the pipeline's WHERE narrowing, that:
    /// writes are OFF BY DEFAULT (disabled → clean -ERR and NO intent executed); enabling them routes
    /// SET/HSET/DEL through <see cref="IMutationIntentExecutor"/> under the session identity with the
    /// right table/op/columns/PK; an identity cannot mutate another tenant's row (zero rows affected,
    /// row unchanged); identity is fail-closed before AUTH over the wire; and unknown table/column and
    /// malformed JSON are clean -ERRs that execute nothing. Composite PKs flow positionally, never [0].
    /// </summary>
    public sealed class RespWriteCommandTests
    {
        /// <summary>
        /// One command and all it does: the reply, the intents handed to the pipeline, and the rows that
        /// changed. The defaults are tenant 1 with writes enabled, against the rows of
        /// <see cref="FakeMutationIntentExecutor"/>, where users:3 is tenant 2's.
        /// </summary>
        private sealed record Case(string Name, string[] Command, string Expected)
        {
            public bool Writes { get; init; } = true;
            public bool Resp3 { get; init; }
            public Func<IDbModel> Model { get; init; } = BuildModel;

            /// <summary>The batch action the pipeline vetoes, as a policy or tenant transformer would.</summary>
            public int? VetoAt { get; init; }

            /// <summary>What the pipeline answers instead of writing.</summary>
            public MutationIntentResult? Answer { get; init; }
        }

        private static readonly MutationIntentResult NullAffected = new() { Value = 1L, AffectedRows = null };

        private static readonly Case[] Cases =
        [
            // Off by default: no intent is built.
            new("Set_WritesDisabled", ["SET", "users:1", """{"name":"changed"}"""], "reply = -ERR write commands are disabled") { Writes = false },
            new("HSet_WritesDisabled", ["HSET", "users:1", "name", "changed"], "reply = -ERR write commands are disabled") { Writes = false },
            new("Del_WritesDisabled", ["DEL", "users:1"], "reply = -ERR write commands are disabled") { Writes = false },
            new("MSet_WritesDisabled", ["MSET", "users:1", """{"name":"x"}""", "users:2", """{"name":"y"}"""], "reply = -ERR write commands are disabled") { Writes = false },

            // SET: an update under the session's identity; the key comes from the key, never from the body.
            new("Set_UpdatesRow", ["SET", "users:1", """{"name":"alice2"}"""], """
                reply = +OK
                intent[0] = Update dbo.users [1L] {name: "alice2"} as {tenantId: 1}
                users(1).name = "alice2"
                """),
            // An absent row is not inserted, and a zero-row write is never +OK.
            new("Set_MissingRow", ["SET", "users:999", """{"name":"ghost"}"""], """
                reply = $nil
                intent[0] = Update dbo.users [999L] {name: "ghost"} as {tenantId: 1}
                """),
            // Another tenant's row answers exactly like a missing one, in RESP2 and RESP3.
            new("Set_AnotherTenantsRow", ["SET", "users:3", """{"name":"hacked"}"""], """
                reply = $nil
                intent[0] = Update dbo.users [3L] {name: "hacked"} as {tenantId: 1}
                """),
            new("Set_Resp3_MissingRow", ["SET", "users:999", """{"name":"ghost"}"""], """
                reply = _
                intent[0] = Update dbo.users [999L] {name: "ghost"} as {tenantId: 1}
                """) { Resp3 = true },
            new("Set_Resp3_AnotherTenantsRow", ["SET", "users:3", """{"name":"hacked"}"""], """
                reply = _
                intent[0] = Update dbo.users [3L] {name: "hacked"} as {tenantId: 1}
                """) { Resp3 = true },
            new("Set_Resp3_UpdatesRow", ["SET", "users:1", """{"name":"alice2"}"""], """
                reply = +OK
                intent[0] = Update dbo.users [1L] {name: "alice2"} as {tenantId: 1}
                users(1).name = "alice2"
                """) { Resp3 = true },
            // The update's Value is the key: read as a count, key 0 would look like nothing written.
            new("Set_PkValueZero", ["SET", "users:0", """{"name":"zero2"}"""], """
                reply = +OK
                intent[0] = Update dbo.users [0L] {name: "zero2"} as {tenantId: 1}
                users(0).name = "zero2"
                """),
            new("Set_NullAffectedRows_IsNoSuccess", ["SET", "users:1", """{"name":"x"}"""], """
                reply = $nil
                intent[0] = Update dbo.users [1L] {name: "x"} as {tenantId: 1}
                """) { Answer = NullAffected },
            new("Set_CompositePk_InSchemaOrder", ["SET", "order_items:10:2", """{"sku":"gizmo"}"""], """
                reply = +OK
                intent[0] = Update dbo.order_items [10L, 2L] {sku: "gizmo"} as {tenantId: 1}
                order_items(10,2).sku = "gizmo"
                """),
            new("Set_BodyPrimaryKeyMatchingKey_IsNotWritten", ["SET", "users:1", """{"id":1,"name":"alice3"}"""], """
                reply = +OK
                intent[0] = Update dbo.users [1L] {name: "alice3"} as {tenantId: 1}
                users(1).name = "alice3"
                """),
            new("Set_BodyPrimaryKeyConflictingWithKey", ["SET", "users:1", """{"id":2,"name":"x"}"""],
                "reply = -ERR primary-key column 'id' in the body does not match the key"),
            new("Set_NoWritableColumns", ["SET", "users:1", "{}"], "reply = -ERR SET requires at least one non-primary-key column value"),
            new("Set_MalformedJson", ["SET", "users:1", "not-json"], "reply = -ERR value is not valid JSON"),
            new("Set_UnknownColumn", ["SET", "users:1", """{"nope":"x"}"""], "reply = -ERR unknown column 'nope'"),
            // Carried as data, never spliced into text.
            new("Set_ValueWithSqlMetacharacters", ["SET", "users:1", """{"name":"'; DROP TABLE users;--"}"""], """
                reply = +OK
                intent[0] = Update dbo.users [1L] {name: "'; DROP TABLE users;--"} as {tenantId: 1}
                users(1).name = "'; DROP TABLE users;--"
                """),

            // HSET: the reply counts the fields written, 0 when no row was.
            new("HSet_SetsNamedColumns", ["HSET", "users:1", "name", "bob"], """
                reply = :1
                intent[0] = Update dbo.users [1L] {name: "bob"} as {tenantId: 1}
                users(1).name = "bob"
                """),
            new("HSet_PrimaryKeyColumn", ["HSET", "users:1", "id", "9"],
                "reply = -ERR cannot set primary-key column 'id' via HSET; it is addressed by the key"),
            new("HSet_OddArgumentCount", ["HSET", "users:1", "name"], "reply = -ERR wrong number of arguments for 'hset' command"),
            new("HSet_AnotherTenantsRow", ["HSET", "users:3", "name", "hacked"], """
                reply = :0
                intent[0] = Update dbo.users [3L] {name: "hacked"} as {tenantId: 1}
                """),
            new("HSet_MissingRow", ["HSET", "users:999", "name", "ghost"], """
                reply = :0
                intent[0] = Update dbo.users [999L] {name: "ghost"} as {tenantId: 1}
                """),
            new("HSet_NullAffectedRows", ["HSET", "users:1", "name", "x"], """
                reply = :0
                intent[0] = Update dbo.users [1L] {name: "x"} as {tenantId: 1}
                """) { Answer = NullAffected },

            // DEL: the pipeline decides hard or soft. One key is one intent; more are one batch, so one
            // transaction, per table. The reply counts the rows deleted, not the keys sent.
            new("Del_SingleKey", ["DEL", "users:1"], """
                reply = :1
                intent[0] = Delete dbo.users [1L] {} as {tenantId: 1}
                users(1) = gone
                """),
            new("Del_CompositePk_InSchemaOrder", ["DEL", "order_items:10:2"], """
                reply = :1
                intent[0] = Delete dbo.order_items [10L, 2L] {} as {tenantId: 1}
                order_items(10,2) = gone
                """),
            new("Del_AnotherTenantsRow", ["DEL", "users:3"], """
                reply = :0
                intent[0] = Delete dbo.users [3L] {} as {tenantId: 1}
                """),
            new("Del_MultipleKeys_OneBatch", ["DEL", "users:1", "users:2"], """
                reply = :2
                batch[0] = dbo.users Delete {id: 1L}, Delete {id: 2L} as {tenantId: 1}
                users(1) = gone
                users(2) = gone
                """),
            new("Del_MultipleKeys_CountsOnlyRowsDeleted", ["DEL", "users:1", "users:999"], """
                reply = :1
                batch[0] = dbo.users Delete {id: 1L}, Delete {id: 999L} as {tenantId: 1}
                users(1) = gone
                """),
            new("Del_MultipleKeys_OneVetoed_DeletesNothing", ["DEL", "users:1", "users:2"], """
                reply = -ERR internal error
                batch[0] = dbo.users Delete {id: 1L}, Delete {id: 2L} as {tenantId: 1}
                """) { VetoAt = 1 },
            new("Del_KeysAcrossTables_BatchesPerTable", ["DEL", "users:1", "order_items:10:2", "users:2"], """
                reply = :3
                batch[0] = dbo.users Delete {id: 1L}, Delete {id: 2L} as {tenantId: 1}
                batch[1] = dbo.order_items Delete {line_no: 2L, order_id: 10L} as {tenantId: 1}
                users(1) = gone
                users(2) = gone
                order_items(10,2) = gone
                """),
            new("Del_OneBadKey_RejectsWholeCommand", ["DEL", "users:1", "ghosts:1"], "reply = -ERR unknown table 'ghosts'"),

            // MSET: SET for many keys, batched as DEL is; every pair is checked before any is written.
            new("MSet_OneBatch", ["MSET", "users:1", """{"name":"alice2"}""", "users:2", """{"name":"bob2"}"""], """
                reply = :2
                batch[0] = dbo.users Update {id: 1L, name: "alice2"}, Update {id: 2L, name: "bob2"} as {tenantId: 1}
                users(1).name = "alice2"
                users(2).name = "bob2"
                """),
            new("MSet_SinglePair_UsesSingleRowIntent", ["MSET", "users:1", """{"name":"solo"}"""], """
                reply = :1
                intent[0] = Update dbo.users [1L] {name: "solo"} as {tenantId: 1}
                users(1).name = "solo"
                """),
            new("MSet_AnotherTenantsKey_IsNotCounted", ["MSET", "users:1", """{"name":"mine"}""", "users:3", """{"name":"hacked"}"""], """
                reply = :1
                batch[0] = dbo.users Update {id: 1L, name: "mine"}, Update {id: 3L, name: "hacked"} as {tenantId: 1}
                users(1).name = "mine"
                """),
            new("MSet_OddArguments", ["MSET", "users:1", """{"name":"x"}""", "users:2"], "reply = -ERR wrong number of arguments for 'mset' command"),
            new("MSet_MalformedSecondPair", ["MSET", "users:1", """{"name":"x"}""", "users:2", "not-json"], "reply = -ERR value is not valid JSON"),
            new("MSet_BodyPrimaryKeyConflict", ["MSET", "users:1", """{"id":2,"name":"x"}""", "users:2", """{"name":"y"}"""],
                "reply = -ERR primary-key column 'id' in the body does not match the key"),
            new("MSet_MixedTables_BatchesPerTable",
                ["MSET", "users:1", """{"name":"a2"}""", "users:2", """{"name":"b2"}""", "order_items:10:2", """{"sku":"gadget"}"""], """
                reply = :3
                batch[0] = dbo.users Update {id: 1L, name: "a2"}, Update {id: 2L, name: "b2"} as {tenantId: 1}
                batch[1] = dbo.order_items Update {line_no: 2L, order_id: 10L, sku: "gadget"} as {tenantId: 1}
                users(1).name = "a2"
                users(2).name = "b2"
                order_items(10,2).sku = "gadget"
                """),
            new("MSet_OneVetoed_WritesNothing", ["MSET", "users:1", """{"name":"x"}""", "users:2", """{"name":"y"}"""], """
                reply = -ERR internal error
                batch[0] = dbo.users Update {id: 1L, name: "x"}, Update {id: 2L, name: "y"} as {tenantId: 1}
                """) { VetoAt = 1 },

            // Two schemas hold a table "users": the intents carried the bare name, which resolves to
            // neither, and DEL folded both tables' keys into one batch.
            new("Set_SameNamedTables_NamesTheSchema", ["SET", "audit_users:1", """{"name":"x"}"""], """
                reply = +OK
                intent[0] = Update audit.users [1L] {name: "x"} as {tenantId: 1}
                users(1).name = "x"
                """) { Model = TwoSchemas },
            new("Del_SameNamedTables_OneBatchEach", ["DEL", "sales_users:1", "audit_users:2"], """
                reply = :2
                batch[0] = sales.users Delete {id: 1L} as {tenantId: 1}
                batch[1] = audit.users Delete {id: 2L} as {tenantId: 1}
                users(1) = gone
                users(2) = gone
                """) { Model = TwoSchemas },

            // tbl_people.col_nick is served as people.nick: an error carries only names the caller sent.
            new("Set_UnknownColumn_NamesNoDatabaseName", ["SET", "people:1", """{"nope":"x"}"""], "reply = -ERR unknown column 'nope'") { Model = RenamedTable },
            new("Set_BadValue_NamesNoDatabaseName", ["SET", "people:1", """{"nick":{"a":1}}"""],
                "reply = -ERR column 'nick': value must be a JSON scalar (string, number, boolean, or null)") { Model = RenamedTable },
            new("HSet_UnknownColumn_NamesNoDatabaseName", ["HSET", "people:1", "nope", "x"], "reply = -ERR unknown column 'nope'") { Model = RenamedTable },
        ];

        public static TheoryData<string> CaseNames => new(Cases.Select(c => c.Name));

        [Theory]
        [MemberData(nameof(CaseNames))]
        public async Task A_write_command_replies_and_writes_as_expected(string name)
        {
            var c = Cases.Single(x => x.Name == name);
            var model = c.Model();
            var executor = new FakeMutationIntentExecutor(model) { FailBatchActionAtIndex = c.VetoAt, Answer = c.Answer };
            var session = new RespSession(1);
            session.Authenticate(new Dictionary<string, object?> { ["tenantId"] = 1 });
            if (c.Resp3)
                session.Protocol = RespProtocol.Resp3;
            IRespCommandHandler handler = c.Command[0] switch
            {
                "SET" => new RespSetCommandHandler(),
                "HSET" => new RespHSetCommandHandler(),
                "DEL" => new RespDelCommandHandler(),
                _ => new RespMSetCommandHandler(),
            };
            var before = executor.Rows();

            var reply = await handler.HandleAsync(
                new RespCommandContext(c.Command, session, Services(model, executor, new RespWireOptions { EnableWrites = c.Writes }), null), CancellationToken.None);

            var facts = new Facts();
            facts.AddText("reply", ReplyText(reply));
            for (var i = 0; i < executor.Intents.Count; i++)
            {
                var intent = executor.Intents[i];
                facts.AddText($"intent[{i}]", $"{intent.Action} {intent.Table} {Facts.Show(intent.PrimaryKey)} {Facts.Show(intent.Data)} as {Facts.Show(intent.UserContext)}");
            }
            for (var i = 0; i < executor.BatchIntents.Count; i++)
            {
                var batch = executor.BatchIntents[i];
                var actions = string.Join(", ", batch.Actions.Select(a => $"{a.Action} {Facts.Show(a.Data)}"));
                facts.AddText($"batch[{i}]", $"{batch.Table} {actions} as {Facts.Show(batch.UserContext)}");
            }
            facts.AddChanges(before, executor.Rows());
            facts.Verify(c.Expected);
        }

        /// <summary>The reply as the wire marks it: a RESP2 nil and a RESP3 null stay apart.</summary>
        private static string ReplyText(RespValue reply) => reply switch
        {
            RespSimpleString s => "+" + s.Value,
            RespError e => "-" + e.Message,
            RespInteger i => ":" + i.Value,
            RespBulkString { Value: null } => "$nil",
            RespNull => "_",
            _ => throw new TestFaultException($"no write command replies {reply}."),
        };

        // ---- identity fail-closed over the wire (slice-1 fixture) -----------

        [Fact]
        public async Task Set_BeforeAuth_IsRefusedWithNoAuth_NeverExecutes()
        {
            var store = new FakeRespCredentialStore();
            var mutation = new FakeMutationIntentExecutor(BuildModel());
            var services = Services(BuildModel(), mutation, new RespWireOptions { EnableWrites = true });
            var options = new RespWireOptions { RequireAuthentication = true, EnableWrites = true, AllowCleartextAuth = true };

            await using var fixture = await RespFixture.StartAsync(store, services, options, new RespSetCommandHandler());
            await fixture.Client.SendCommandAsync("SET", "users:1", "{\"name\":\"x\"}");
            var reply = await fixture.Client.ReadReplyAsync();

            Assert.Equal(RespValue.Err(RespProtocol.NoAuthError), reply);
            Assert.Empty(mutation.Intents); // an unauthenticated write must never reach the pipeline
        }

        // ---- fixtures -------------------------------------------------------

        private static ServiceProvider Services(IDbModel model, IMutationIntentExecutor executor, RespWireOptions options) =>
            new ServiceCollection()
                .AddSingleton<IQueryIntentExecutor>(new FakeIntentExecutor(model))
                .AddSingleton(executor)
                .AddSingleton(options)
                .BuildServiceProvider();

        private static IDbModel TwoSchemas() => ModelOf(
            FakeTable("users", "sales", "sales_users", Col("id", "int", 1, pk: true), Col("name", "varchar", 2)),
            FakeTable("users", "audit", "audit_users", Col("id", "int", 1, pk: true), Col("name", "varchar", 2)));

        private static IDbModel RenamedTable() => ModelOf(FakeTable("tbl_people", "dbo", "people",
            Col("id", "int", 1, pk: true),
            new ColumnDto { ColumnName = "col_nick", GraphQlName = "nick", DataType = "varchar", OrdinalPosition = 2 }));

        private static IDbModel ModelOf(params IDbTable[] tables)
        {
            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(tables);
            return model;
        }

        private static IDbModel BuildModel()
        {
            var users = FakeTable("users",
                Col("id", "int", 1, pk: true),
                Col("name", "varchar", 2),
                Col("tenant_id", "int", 3));

            var orderItems = FakeTable("order_items",
                Col("order_id", "int", 1, pk: true),
                Col("line_no", "int", 2, pk: true),
                Col("sku", "varchar", 3));

            var model = Substitute.For<IDbModel>();
            model.Tables.Returns(new[] { users, orderItems });
            model.GetTableFromDbName(Arg.Any<string>()).Returns(ci =>
                model.Tables.First(t => string.Equals(t.DbName, ci.Arg<string>(), StringComparison.OrdinalIgnoreCase)));
            return model;
        }

        private static ColumnDto Col(string name, string type, int ordinal, bool pk = false) =>
            new() { ColumnName = name, GraphQlName = name, DataType = type, OrdinalPosition = ordinal, IsPrimaryKey = pk };

        private static IDbTable FakeTable(string name, params ColumnDto[] columns) =>
            FakeTable(name, "dbo", name, columns);

        private static IDbTable FakeTable(string name, string schema, string graphQlName, params ColumnDto[] columns)
        {
            var t = Substitute.For<IDbTable>();
            t.DbName.Returns(name);
            t.GraphQlName.Returns(graphQlName);
            t.TableSchema.Returns(schema);
            t.Columns.Returns(columns);
            t.KeyColumns.Returns(columns.Where(c => c.IsPrimaryKey));
            return t;
        }
    }

    /// <summary>
    /// A tenant-aware fake mutation executor. It models the mutation pipeline's WHERE narrowing: an
    /// UPDATE/DELETE addresses a row by its positional primary key AND, when the row carries a
    /// <c>tenant_id</c>, only when the intent's <c>tenantId</c> matches — so a write against another
    /// tenant's row simply affects zero rows and leaves the store untouched. Records every intent so
    /// routing, identity propagation and off-by-default behavior are assertable.
    /// </summary>
    internal sealed class FakeMutationIntentExecutor : IMutationIntentExecutor
    {
        private readonly IDbModel _model;
        private readonly Dictionary<string, List<Dictionary<string, object?>>> _store;

        public List<MutationIntent> Intents { get; } = new();

        public FakeMutationIntentExecutor(IDbModel model)
        {
            _model = model;
            _store = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal)
            {
                ["users"] = new()
                {
                    // id 0 pins the "PK value 0" fixture case: reading the update intent's Value as a
                    // count would MISFIRE here (Value == 0 reads as "nothing written" for a real write).
                    Row(("id", 0), ("name", "zero"), ("tenant_id", 1)),
                    Row(("id", 1), ("name", "alice"), ("tenant_id", 1)),
                    Row(("id", 2), ("name", "bob"), ("tenant_id", 1)),
                    Row(("id", 3), ("name", "carol"), ("tenant_id", 2)),
                },
                ["order_items"] = new()
                {
                    Row(("order_id", 10), ("line_no", 2), ("sku", "widget")),
                },
            };
        }

        // IDbModel.TryGetTableFromClientName's rule: "schema.name" resolves exactly; a bare name
        // resolves only when exactly one table carries it, else the write misses.
        private IDbTable ResolveClientName(string clientName)
        {
            var dot = clientName.IndexOf('.');
            if (dot > 0)
            {
                var qualified = _model.Tables.SingleOrDefault(t =>
                    string.Equals(t.TableSchema, clientName[..dot], StringComparison.OrdinalIgnoreCase)
                    && string.Equals(t.DbName, clientName[(dot + 1)..], StringComparison.OrdinalIgnoreCase));
                if (qualified is not null)
                    return qualified;
            }
            var bare = _model.Tables.Where(t => string.Equals(t.DbName, clientName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (bare.Count != 1)
                throw new BifrostExecutionError($"table '{clientName}' does not resolve to exactly one table.");
            return bare[0];
        }

        /// <summary>A copy of every row, by table and key.</summary>
        public Dictionary<string, IReadOnlyDictionary<string, object?>> Rows() => _store
            .SelectMany(t => t.Value.Select(r => (
                Key: $"{t.Key}({(t.Key == "users" ? Token(r["id"]) : $"{Token(r["order_id"])},{Token(r["line_no"])}")})",
                Row: (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(r))))
            .ToDictionary(r => r.Key, r => r.Row);

        /// <summary>When set, a single intent writes nothing and is answered with this.</summary>
        public MutationIntentResult? Answer { get; init; }

        public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
        {
            Intents.Add(intent);
            if (Answer is not null)
                return Task.FromResult(Answer);
            var table = ResolveClientName(intent.Table);
            var keyColumns = table.KeyColumns.ToList();
            var rows = _store[table.DbName];

            var match = rows.FirstOrDefault(r =>
                keyColumns.Select((c, i) => Token(r[c.ColumnName]) == Token(intent.PrimaryKey![i])).All(x => x)
                && Visible(r, intent.UserContext));

            var affected = 0;
            if (match is not null)
            {
                if (intent.Action == MutationIntentAction.Update)
                    foreach (var kv in intent.Data)
                        match[kv.Key] = kv.Value;
                else if (intent.Action == MutationIntentAction.Delete)
                    rows.Remove(match);
                affected = 1;
            }

            // Mirror TableMutationPipeline's real return contract (MutationIntentExecutor):
            //  - Update: Value is the KEY on a single-key table (NOT a count), the real count is AffectedRows.
            //  - Delete: Value already IS the affected count; AffectedRows is null.
            // A fake that returned Value=count for updates would hide the very bug these tests pin.
            if (intent.Action == MutationIntentAction.Update)
            {
                var value = keyColumns.Count == 1 ? intent.PrimaryKey![0] : affected;
                return Task.FromResult(new MutationIntentResult { Value = value, AffectedRows = affected });
            }
            return Task.FromResult(new MutationIntentResult { Value = affected });
        }

        /// <summary>
        /// Recorded batch intents, and the switch that makes a batch FAIL midway so atomicity is
        /// observable. A fake that could not fail partway through would make any "the batch rolls
        /// back" assertion vacuous — the loop-per-key implementation would pass it too.
        /// </summary>
        public List<MutationBatchIntent> BatchIntents { get; } = new();

        /// <summary>When set, the batch action at this index throws, as a transformer veto would.</summary>
        public int? FailBatchActionAtIndex { get; set; }

        /// <summary>
        /// Models BatchMutationPipeline: every action runs inside ONE transaction, so a failure
        /// anywhere rolls the whole batch back and the store is left exactly as it was.
        /// </summary>
        public Task<MutationBatchIntentResult> ExecuteBatchAsync(
            MutationBatchIntent intent, CancellationToken cancellationToken = default)
        {
            BatchIntents.Add(intent);
            var table = ResolveClientName(intent.Table);
            var keyColumns = table.KeyColumns.ToList();
            var rows = _store[table.DbName];

            // Snapshot for rollback: the batch commits as a unit or not at all.
            var snapshot = rows.Select(r => new Dictionary<string, object?>(r, StringComparer.Ordinal)).ToList();

            var totalAffected = 0;
            for (var i = 0; i < intent.Actions.Count; i++)
            {
                if (FailBatchActionAtIndex == i)
                {
                    _store[table.DbName] = snapshot; // roll back
                    throw new BifrostExecutionError("batch action vetoed");
                }

                var action = intent.Actions[i];
                var match = rows.FirstOrDefault(r =>
                    keyColumns.All(c =>
                        action.Data.TryGetValue(c.ColumnName, out var v) && Token(r[c.ColumnName]) == Token(v))
                    && Visible(r, intent.UserContext));
                if (match is null)
                    continue;

                if (action.Action == MutationIntentAction.Delete) rows.Remove(match);
                else foreach (var kv in action.Data.Where(d => keyColumns.All(k => k.ColumnName != d.Key))) match[kv.Key] = kv.Value;
                totalAffected++;
            }

            return Task.FromResult(new MutationBatchIntentResult { TotalAffected = totalAffected });
        }

        private static bool Visible(IReadOnlyDictionary<string, object?> row, IDictionary<string, object?> userContext) =>
            !row.ContainsKey("tenant_id")
            || !userContext.TryGetValue("tenantId", out var tenant)
            || Token(row["tenant_id"]) == Token(tenant);

        private static string Token(object? value) =>
            Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

        private static Dictionary<string, object?> Row(params (string Column, object? Value)[] cells) =>
            cells.ToDictionary(c => c.Column, c => c.Value, StringComparer.Ordinal);
    }
}
