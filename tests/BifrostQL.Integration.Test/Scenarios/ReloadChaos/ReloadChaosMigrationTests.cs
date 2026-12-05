using System.Net;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// The game master's migrations, each followed by a reload, with players' sessions held open
/// across all of them: add a column, drop it, rename one (add, copy, drop), add a table, drop
/// it. After every step each door answers as the docs say: GraphQL, pgwire, RESP, MCP and the
/// binary transport serve the new shape from the next request; a pgwire statement prepared
/// before a drop fails at execute with 42703; gRPC keeps its startup contract (a dropped column
/// is left out, a new table is not callable, a dropped table answers UNIMPLEMENTED); and the
/// fingerprint moves on every step and not on a reload that changed nothing.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class ReloadChaosMigrationTests
{
    public static TheoryData<ChaosEngine> Engines => ReloadChaosTests.Engines;

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Every_migration_reaches_every_front_door_after_its_reload(ChaosEngine engine)
    {
        Skip.IfNot(ChaosDatabase.IsAvailable(engine), ChaosDatabase.UnavailableReason(engine));
        await using var db = await ChaosDatabase.CreateAsync(engine, "reload chaos migrations");
        await using var host = await ChaosHost.StartAsync(db);
        await using var ash = await PlayerSession.OpenAsync(host, ChaosHost.Ash);
        var hashes = new List<string> { await host.CurrentSchemaHashAsync() };

        async Task ReloadAsync(int step)
        {
            // Rotate the triggers: the HTTP mount and host code reach the same reloader.
            if (step % 2 == 0)
            {
                var ack = await host.ReloadViaHttpAsync();
                ack.Status.Should().Be(HttpStatusCode.OK, ack.Body);
                ack.Changed.Should().BeTrue($"migration step {step} changed the schema");
                hashes.Add(ack.SchemaHash!);
            }
            else
            {
                var result = await host.ReloadViaHostAsync();
                result.Succeeded.Should().BeTrue(result.Error);
                result.Changed.Should().BeTrue($"migration step {step} changed the schema");
                hashes.Add(result.SchemaHash!);
            }
        }

        // ---- 1. add players.mood
        await db.ExecuteAllAsync(GameWorld.Migrations.AddMood(engine));
        using (var stale = await host.GraphQlAsync(ChaosHost.Ash, "{ players { data { id mood } } }"))
            stale.RootElement.TryGetProperty("errors", out _).Should().BeTrue("the column is invisible until a reload");
        await ReloadAsync(0);

        using (var doc = await host.GraphQlAsync(ChaosHost.Ash, "{ players { data { id mood } } }"))
            Moods(doc).Should().HaveCount(6).And.OnlyContain(m => m == "calm");
        (await Pg.QueryAsync(ash.PgConnection, "SELECT id, mood FROM players WHERE id = 2"))
            .Should().ContainSingle().Which["mood"].Should().Be("calm");
        Json(await ash.Resp.CallAsync("GET", "players:3")).GetProperty("mood").GetString().Should().Be("calm");
        using (var bin = await ash.Binary.QueryAsync("{ players { data { id mood } } }", uploadChunkBytes: 8))
            Moods(bin).Should().HaveCount(6).And.OnlyContain(m => m == "calm");
        var (mcp, mcpError) = await Mcp.QueryAsync(ash.McpSession, "players");
        mcpError.Should().BeNull();
        mcp!.Value.GetProperty("rows")[0].GetProperty("mood").GetString().Should().Be("calm");
        // gRPC's contract is fixed at startup: the new column is not on the wire, the rest is.
        var grpcRows = await ash.Grpc.Reads.ListAsync("players", GrpcClient.As(ChaosHost.Ash));
        grpcRows.Should().HaveCount(6).And.OnlyContain(r => !r.ContainsKey("mood"));

        // A statement prepared now names the column the next step drops. (No parameters: Npgsql
        // binds them in binary, which the front door refuses by design.)
        await using var prepared = Pg.Command("SELECT id, mood FROM players WHERE id = 1", ash.PgConnection);
        await prepared.PrepareAsync();
        (await Pg.ReadAsync(prepared)).Should().ContainSingle().Which["mood"].Should().Be("calm");

        // ---- 2. drop players.mood
        await db.ExecuteAllAsync(GameWorld.Migrations.DropMood(engine));
        using (var stale = await host.GraphQlAsync(ChaosHost.Ash, "{ players { data { id mood } } }"))
            AssertRefusedWithoutRows(stale, "players", "before the reload the old model names a column the database dropped");
        using (var stillFine = await host.GraphQlAsync(ChaosHost.Ash, "{ players { data { id handle } } }"))
            stillFine.RootElement.GetProperty("data").GetProperty("players").GetProperty("data").GetArrayLength().Should().Be(6);
        await ReloadAsync(1);

        var drop = async () => await Pg.ReadAsync(prepared);
        (await drop.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42703",
            "a prepared statement is translated against the live model at execute");
        using (var gone = await host.GraphQlAsync(ChaosHost.Ash, "{ players { data { id mood } } }"))
            AssertRefusedWithoutRows(gone, "players", "the column left the model");
        Json(await ash.Resp.CallAsync("GET", "players:3")).TryGetProperty("mood", out _).Should().BeFalse();
        (mcp, mcpError) = await Mcp.QueryAsync(ash.McpSession, "players");
        mcp!.Value.GetProperty("rows")[0].TryGetProperty("mood", out _).Should().BeFalse();
        (await ash.Grpc.Reads.ListAsync("players", GrpcClient.As(ChaosHost.Ash))).Should().HaveCount(6);

        // ---- 3. rename items.rarity -> items.tier (add, copy, drop)
        await db.ExecuteAllAsync(GameWorld.Migrations.RenameRarityToTier(engine));
        await ReloadAsync(2);
        using (var doc = await host.GraphQlAsync(ChaosHost.Ash, "{ items { data { id tier } } }"))
        {
            var tiers = doc.RootElement.GetProperty("data").GetProperty("items").GetProperty("data").EnumerateArray()
                .ToDictionary(r => r.GetProperty("id").GetInt32(), r => r.GetProperty("tier").GetString());
            tiers.Should().BeEquivalentTo(GameWorld.Items.ToDictionary(i => i.Id, i => (string?)i.Rarity));
        }
        using (var old = await host.GraphQlAsync(ChaosHost.Ash, "{ items { data { id rarity } } }"))
            AssertRefusedWithoutRows(old, "items", "the old name is gone");
        (await Pg.QueryAsync(ash.PgConnection, "SELECT id, tier FROM items WHERE id = 3"))
            .Should().ContainSingle().Which["tier"].Should().Be("epic");
        var items = await ash.Grpc.Reads.ListAsync("items", GrpcClient.As(ChaosHost.Ash));
        items.Should().HaveCount(4);
        items.Should().OnlyContain(r => !r.ContainsKey("rarity") && !r.ContainsKey("tier") && r.ContainsKey("name"),
            "gRPC leaves the dropped column out and gains the new one only at restart");

        // ---- 4. add quests
        await db.ExecuteAllAsync(GameWorld.Migrations.AddQuests(engine));
        await ReloadAsync(3);
        using (var doc = await host.GraphQlAsync(ChaosHost.Ash, "{ quests { data { id title } } }"))
            doc.RootElement.GetProperty("data").GetProperty("quests").GetProperty("data").EnumerateArray()
                .Select(r => r.GetProperty("title").GetString()).Should().BeEquivalentTo("Quench the Caldera", "Thaw the Hollow");
        (await Pg.QueryAsync(ash.PgConnection, "SELECT id, title FROM quests")).Should().HaveCount(2);
        Json(await ash.Resp.CallAsync("GET", "quests:2")).GetProperty("title").GetString().Should().Be("Thaw the Hollow");
        (mcp, mcpError) = await Mcp.QueryAsync(ash.McpSession, "quests");
        mcpError.Should().BeNull();
        mcp!.Value.GetProperty("totalCount").GetInt32().Should().Be(2);
        (await RawGrpcStatus(host, "Listquests")).Should().Be(StatusCode.Unimplemented, "new tables reach gRPC at restart");

        // ---- 5. drop quests
        await db.ExecuteAllAsync(GameWorld.Migrations.DropQuests(engine));
        await ReloadAsync(4);
        using (var doc = await host.GraphQlAsync(ChaosHost.Ash, "{ quests { data { id } } }"))
            AssertRefusedWithoutRows(doc, "quests", "the table left the model");
        var pgGone = async () => await Pg.QueryAsync(ash.PgConnection, "SELECT id FROM quests");
        (await pgGone.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42601", "pgwire answers an unknown relation with syntax_error (documented)");
        (await ash.Resp.CallAsync("GET", "quests:2")).Should().BeOfType<RespClient.Error>();
        (_, mcpError) = await Mcp.QueryAsync(ash.McpSession, "quests");
        mcpError.Should().NotBeNull();

        // The fingerprint is the schema's content: every step moves it. Two steps undo the one
        // before them, so they bring back an earlier schema and its fingerprint: dropping mood
        // restores the starting schema, and dropping quests restores the post-rename schema.
        // The three distinct schemas (start, +mood, post-rename) and +quests all differ.
        hashes.Should().HaveCount(6);
        for (var i = 1; i < hashes.Count; i++)
            hashes[i].Should().NotBe(hashes[i - 1], $"migration step {i - 1} changed the schema");
        hashes[2].Should().Be(hashes[0], "dropping the only added column restores the starting schema");
        hashes[5].Should().Be(hashes[3], "dropping the only added table restores the post-rename schema");
        new[] { hashes[0], hashes[1], hashes[3], hashes[4] }.Should().OnlyHaveUniqueItems();
        var noop = await host.ReloadViaHttpAsync();
        noop.Changed.Should().BeFalse();
        noop.SchemaHash.Should().Be(hashes[^1]);

        // The sessions held open through all of it still answer the base question correctly.
        var answers = await ash.AskEveryDoorAsync();
        answers.Select(a => Oracle.Check(a, ChaosHost.Ash, Oracle.Open)).Where(f => f is not null).Should().BeEmpty();
        // The one expected Error line: step 2's deliberate stale GraphQL read of the dropped
        // column, a documented DATABASE_ERROR refusal that the GraphQL logging module logs.
        host.UnexpectedErrors("[code, DATABASE_ERROR], [path, players]").Should().BeEmpty();
    }

    /// <summary>
    /// A column dropped in the database before the reload: the old model still names it, so a
    /// pgwire read of it fails in the database. That failure is a statement error, never a
    /// session error: the same connection runs the next statement.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task A_pgwire_statement_failing_in_the_database_leaves_the_session_usable(ChaosEngine engine)
    {
        Skip.IfNot(ChaosDatabase.IsAvailable(engine), ChaosDatabase.UnavailableReason(engine));
        await using var db = await ChaosDatabase.CreateAsync(engine, "reload chaos pg db error");
        await using var host = await ChaosHost.StartAsync(db);
        await db.ExecuteAllAsync(GameWorld.Migrations.AddMood(engine));
        (await host.ReloadViaHostAsync()).Succeeded.Should().BeTrue();
        await db.ExecuteAllAsync(GameWorld.Migrations.DropMood(engine));
        var clientLogs = new Microsoft.Extensions.Logging.Testing.FakeLogCollector();
        using var clientLog = Microsoft.Extensions.Logging.LoggerFactory.Create(b => b
            .SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace)
            .AddProvider(new Microsoft.Extensions.Logging.Testing.FakeLoggerProvider(clientLogs)));
        await using var conn = await Pg.OpenAsync(host, ChaosHost.Ash, clientLog);
        string ClientLog() => string.Join(Environment.NewLine, clientLogs.GetSnapshot()
            .Select(r => $"[{r.Level}] {r.Category}: {r.Message} :: {r.Exception}"));

        foreach (var sql in new[] { "SELECT id, mood FROM players", "SELECT * FROM players" })
        {
            var failing = async () => await Pg.QueryAsync(conn, sql);
            var thrown = (await failing.Should().ThrowAsync<PostgresException>($"the database no longer has the column ({sql})")).Which;
            conn.FullState.Should().Be(System.Data.ConnectionState.Open,
                $"a statement error must not break the session ({sql}). Thrown: {thrown.Severity} {thrown.SqlState} {thrown.MessageText}. Npgsql log:{Environment.NewLine}{ClientLog()}");
            (await Pg.QueryAsync(conn, "SELECT id, handle FROM players")).Should().HaveCount(6);
        }
    }

    private static async Task<StatusCode> RawGrpcStatus(ChaosHost host, string method)
    {
        using var channel = global::Grpc.Net.Client.GrpcChannel.ForAddress($"http://127.0.0.1:{host.Ports.Grpc}");
        var marshaller = Marshallers.Create<byte[]>(v => v, b => b);
        var m = new Method<byte[], byte[]>(MethodType.Unary, "bifrostql.BifrostQuery", method, marshaller, marshaller);
        try
        {
            await channel.CreateCallInvoker().AsyncUnaryCall(m, null, GrpcClient.Options(ChaosHost.Ash), Array.Empty<byte>());
            return StatusCode.OK;
        }
        catch (RpcException ex)
        {
            return ex.StatusCode;
        }
    }

    private static List<string?> Moods(JsonDocument doc)
    {
        if (doc.RootElement.TryGetProperty("errors", out var e))
            throw new Xunit.Sdk.XunitException("unexpected errors: " + e.GetRawText());
        return doc.RootElement.GetProperty("data").GetProperty("players").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("mood").GetString()).ToList();
    }

    private static JsonElement Json(object? respReply)
    {
        respReply.Should().BeOfType<string>(RespClient.Describe(respReply));
        using var doc = JsonDocument.Parse((string)respReply!);
        return doc.RootElement.Clone();
    }

    /// <summary>A documented refusal: errors, and no rows for the field (never a partial answer).</summary>
    private static void AssertRefusedWithoutRows(JsonDocument doc, string field, string because)
    {
        var root = doc.RootElement;
        root.TryGetProperty("errors", out var errors).Should().BeTrue(because);
        errors.GetArrayLength().Should().BeGreaterThan(0);
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty(field, out var value))
            value.ValueKind.Should().Be(JsonValueKind.Null, "a refused field carries no rows");
    }
}
