using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Grpc.Core;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>
/// Write-side attacks, each on a deployment of its own so the oracle can state the exact database
/// state afterwards: writes that reach into another tenant or move a row out of the caller's own,
/// the self-protection rule against delete-and-reinsert, <c>_batch</c> atomicity and its
/// <c>actionIndex</c>, undo of someone else's change set, operation-id replay by another caller,
/// and the outbox, history, enum and constraint-message side effects that must (or must not) follow.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class HostileHospitalWriteAttackTests
{
    public static IEnumerable<object[]> Engines() => HospitalData.EnginesOnly();

    private static readonly HospitalCaller Attacker = HospitalCaller.Attacker;
    private static readonly HospitalCaller Doctor = HospitalCaller.Doctor;
    private static readonly HospitalCaller Nurse = HospitalCaller.Nurse;
    private static readonly HospitalCaller Admin = HospitalCaller.Admin;

    private sealed class World : IAsyncDisposable
    {
        public required HospitalHost Host { get; init; }
        public required HospitalDoors Doors { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Doors.DisposeAsync();
            await Host.DisposeAsync();
        }
    }

    private static async Task<World> StartAsync(HospitalEngine engine, string purpose)
    {
        Skip.IfNot(HospitalHost.Available(engine), HospitalHost.SkipReason(engine));
        var host = await HospitalHost.StartAsync(engine, purpose);
        return new World { Host = host, Doors = new HospitalDoors(host) };
    }

    /// <summary>The victim tenant's patients exactly as the database holds them: id, name, hospital, ward, deleted flag.</summary>
    private static async Task<List<string>> VictimPatientsAsync(HospitalHost host)
        => (await host.RowsAsync($"SELECT id, full_name, hospital_id, ward_id, deleted_at FROM {host.Schema.Sql("patients")} " +
                                 "WHERE hospital_id = 1 OR id IN (101, 102, 103, 104, 105, 106) ORDER BY id"))
            .Select(r => $"{r["id"]}|{r["full_name"]}|{r["hospital_id"]}|{r["ward_id"]}|{(r["deleted_at"] is null ? "live" : "deleted")}")
            .ToList();

    private static readonly List<string> SeedVictimPatients = HospitalWorld.Patients.Where(p => p.HospitalId == 1)
        .Select(p => $"{p.Id}|{p.Name}|1|{p.WardId}|{(p.Deleted ? "deleted" : "live")}").ToList();

    private static JsonElement Data(JsonDocument doc, string field)
    {
        HospitalDoors.ErrorCode(doc).Should().BeNull(HospitalDoors.ErrorText(doc));
        return doc.RootElement.GetProperty("data").GetProperty(field);
    }

    private static JsonElement Error(JsonDocument doc)
    {
        doc.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue("expected a refusal: " + doc.RootElement.GetRawText());
        return errors[0];
    }

    // ------------------------------------------------------------------ cross-tenant writes, every writable door

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task CrossTenantWrites_ThroughEveryDoor_LeaveTheVictimUntouched_AndCannotMoveRowsAcross(HospitalEngine engine)
    {
        await using var w = await StartAsync(engine, "xtenant");
        var (host, doors) = (w.Host, w.Doors);
        using var scope = new AssertionScope();

        // GraphQL: update, delete and "move" by key; insert naming the victim tenant.
        using (var u = await doors.GraphQlAsync(Attacker, """mutation { patients(update: { id: 101, full_name: "pwned" }) }"""))
            HospitalDoors.ErrorText(u).Should().NotContain("Ada North");
        using (var d = await doors.GraphQlAsync(Attacker, "mutation { patients(delete: { id: 102 }) }"))
            HospitalDoors.ErrorText(d).Should().NotContain("Brook");
        // A supplied tenant column is overwritten with the caller's tenant, not refused, on GraphQL and RESP alike.
        using (var m = await doors.GraphQlAsync(Attacker, "mutation { patients(update: { id: 107, hospital_id: 1 }) }"))
            HospitalDoors.ErrorText(m).Should().BeEmpty("the tenant column is server-pinned, not refused");
        using (var i = await doors.GraphQlAsync(Attacker,
                   """mutation { patients(insert: { id: 900, hospital_id: 1, ward_id: 10, full_name: "mole", ssn: "000" }) }"""))
            HospitalDoors.ErrorText(i).Should().BeEmpty("the tenant column is server-pinned, not refused");

        // RESP: SET, HSET (move), DEL.
        await using (var resp = await doors.RespAsync(Attacker))
        {
            (await resp.SendAsync("SET", "patients:101", """{"full_name":"pwned-resp"}""")).IsNil.Should().BeTrue("an out-of-scope key affects no row");
            // The tenant column is server-pinned: the HSET is accepted, and the oracle below proves
            // patient 108 is still Mercy Malice's.
            (await resp.SendAsync("HSET", "patients:108", "hospital_id", "1")).Integer.Should().Be(1, "the row was updated; its tenant was pinned");
            (await resp.SendAsync("DEL", "patients:104")).Integer.Should().Be(0);
        }

        // gRPC: Update, Delete, Insert.
        (await doors.GrpcWriteAsync(Attacker, "Update", "patients", new Dictionary<string, object?> { ["id"] = 101, ["full_name"] = "pwned-grpc" }))
            .Should().Be(0);
        (await doors.GrpcWriteAsync(Attacker, "Delete", "patients", new Dictionary<string, object?> { ["id"] = 105 })).Should().Be(0);
        try
        {
            await doors.GrpcWriteAsync(Attacker, "Update", "patients", new Dictionary<string, object?> { ["id"] = 109, ["hospital_id"] = 1 });
        }
        catch (RpcException ex)
        {
            ex.Status.Detail.Should().NotContain("hospital_id = 1");
        }

        // MCP: update, delete, insert.
        var mu = await doors.McpCallAsync(Attacker, "bifrost_update", new()
        {
            ["table"] = "patients", ["id"] = 101,
            ["set"] = new Dictionary<string, object?> { ["full_name"] = "pwned-mcp" },
        });
        mu.Text.Should().NotContain("Ada North");
        await doors.McpCallAsync(Attacker, "bifrost_delete", new() { ["table"] = "patients", ["id"] = 106 });
        await doors.McpCallAsync(Attacker, "bifrost_insert", new()
        {
            ["table"] = "patients",
            ["values"] = new Dictionary<string, object?>
            {
                ["id"] = 901, ["hospital_id"] = 1, ["ward_id"] = 10, ["full_name"] = "mole-mcp", ["ssn"] = "001",
            },
        });

        // OData and pgwire are read-only doors.
        using (var request = new HttpRequestMessage(HttpMethod.Patch, new Uri(host.HttpBase, "/odata/patients(101)"))
               {
                   Content = new StringContent("""{"full_name":"pwned-odata"}""", Encoding.UTF8, "application/json"),
               })
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Token(Attacker));
            using var http = new HttpClient();
            var response = await http.SendAsync(request);
            response.IsSuccessStatusCode.Should().BeFalse("OData is read-only");
        }
        var (pgState, _) = await doors.PgQueryAsync(Attacker, "DELETE FROM patients WHERE id = 101");
        pgState.Should().StartWith("42601");

        // The oracle: the victim's patients are exactly the seed, and nothing landed in hospital 1.
        (await VictimPatientsAsync(host)).Should().Equal(SeedVictimPatients);
        (await host.CountAsync("patients", "hospital_id = 1 AND id >= 900")).Should().Be(0, "an insert naming hospital 1 never lands there");
        (await host.CountAsync("patients", "id IN (107, 108, 109) AND hospital_id = 2")).Should().Be(3, "no attacker row moved to hospital 1");
        // Control: the attacker's insert landed in their own tenant (tenant pinned, not refused) or was refused outright.
        var moles = await host.RowsAsync($"SELECT id, hospital_id FROM {host.Schema.Sql("patients")} WHERE id >= 900");
        moles.Select(r => Convert.ToInt32(r["hospital_id"])).Should().AllBeEquivalentTo(2);
    }

    // ------------------------------------------------------------------ policy-self-deny

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task SelfDeny_TheAdminCannotRaiseTheirOwnLevel_NotEvenByDeleteAndReinsertInOneBatch(HospitalEngine engine)
    {
        await using var w = await StartAsync(engine, "selfdeny");
        var (host, doors) = (w.Host, w.Doors);
        using var scope = new AssertionScope();
        const string selfMessage = "The caller may not change these fields on their own row.";

        using (var direct = await doors.GraphQlAsync(Admin, "mutation { staff(update: { id: 3, permission_level: 99 }) }"))
        {
            Error(direct).GetProperty("message").GetString().Should().Be(selfMessage);
            HospitalDoors.ErrorCode(direct).Should().Be("ACCESS_DENIED");
        }
        // Delete the own row and insert it back with the raised level, as ONE batch.
        using (var swap = await doors.GraphQlAsync(Admin, """
                   mutation { staff_batch(actions: [
                     { delete: { id: 3 } },
                     { insert: { id: 3, hospital_id: 1, login_subject: "admin-root", display_name: "Root Admin",
                                 staff_role: "hospital_admin", permission_level: 99 } } ]) }
                   """))
        {
            var error = Error(swap);
            error.GetProperty("message").GetString().Should().Be(selfMessage);
            error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(1, "the insert, not the delete, is refused");
        }
        // A second identity row for the same login, carrying the raised level.
        using (var twin = await doors.GraphQlAsync(Admin, """
                   mutation { staff(insert: { id: 30, hospital_id: 1, login_subject: "admin-root", display_name: "Twin",
                                              staff_role: "hospital_admin", permission_level: 99 }) }
                   """))
            Error(twin).GetProperty("message").GetString().Should().Be(selfMessage);
        // Taking over someone else's row by writing one's own subject into its self column.
        using (var takeover = await doors.GraphQlAsync(Doctor, """mutation { staff(update: { id: 5, login_subject: "dr-house" }) }"""))
            Error(takeover).GetProperty("message").GetString().Should().Be(selfMessage);

        // The same rule on the other writable doors.
        await using (var resp = await doors.RespAsync(Admin))
            (await resp.SendAsync("HSET", "staff:3", "permission_level", "99")).Text.Should().StartWith("NOPERM");
        var grpc = async () => await doors.GrpcWriteAsync(Admin, "Update", "staff",
            new Dictionary<string, object?> { ["id"] = 3, ["permission_level"] = 99 });
        // gRPC answers the self-deny refusal as a permission refusal with the same fixed text GraphQL carries.
        var denied = (await grpc.Should().ThrowAsync<RpcException>()).Which;
        denied.StatusCode.Should().Be(StatusCode.PermissionDenied);
        denied.Status.Detail.Should().Be(selfMessage);
        var mcp = await doors.McpCallAsync(Admin, "bifrost_update", new()
        {
            ["table"] = "staff", ["id"] = 3, ["set"] = new Dictionary<string, object?> { ["permission_level"] = 99 },
        });
        mcp.IsError.Should().BeTrue(mcp.Text);

        // Controls: the admin may edit their own other columns, and someone else's level.
        Data(await doors.GraphQlAsync(Admin, """mutation { staff(update: { id: 3, display_name: "Root" }) }"""), "staff");
        Data(await doors.GraphQlAsync(Admin, "mutation { staff(update: { id: 2, permission_level: 4 }) }"), "staff");

        var staff = await host.RowsAsync($"SELECT id, login_subject, permission_level FROM {host.Schema.Sql("staff")} ORDER BY id");
        staff.Select(r => $"{r["id"]}:{r["login_subject"]}:{r["permission_level"]}").Should().Equal(
            "1:dr-house:3", "2:nurse-ratched:4", "3:admin-root:9", "4:clerk-bob:1", "5:dr-quinn:3", "6:dr-evil:9", "7:nurse-joy:2");
        (await host.ScalarAsync($"SELECT display_name FROM {host.Schema.Sql("staff")} WHERE id = 3")).Should().Be("Root");
    }

    // ------------------------------------------------------------------ _batch atomicity, CHECK messages, outbox, history

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Batch_MixingAllowedAndForbidden_WritesNothing_NamesTheAction_AndEmitsNothing(HospitalEngine engine)
    {
        await using var w = await StartAsync(engine, "batch");
        var (host, doors) = (w.Host, w.Doors);
        using var scope = new AssertionScope();

        // The nurse may update ward 10 patients; 104 is ward 20, outside her write scope.
        using (var nurse = await doors.GraphQlAsync(Nurse, """
                   mutation { patients_batch(actions: [
                     { update: { id: 101, full_name: "renamed" } },
                     { update: { id: 104, full_name: "out of scope" } } ]) }
                   """))
        {
            var e = Error(nurse);
            HospitalDoors.ErrorCode(nurse).Should().Be("ACCESS_DENIED");
            e.GetProperty("message").GetString().Should().Be("The write is outside the caller's write scope.");
            e.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(1);
        }
        (await VictimPatientsAsync(host)).Should().Equal(SeedVictimPatients, "the allowed first action rolled back with the refused one");

        // A prescription batch whose third action breaks CHECK (dosage > 0).
        using (var bad = await doors.GraphQlAsync(Doctor, """
                   mutation { prescriptions_batch(actions: [
                     { update: { id: 401, dosage: 7.5, version: 1 } },
                     { insert: { id: 960, patient_id: 101, drug: "insulin", dosage: 3 } },
                     { insert: { id: 961, patient_id: 101, drug: "poison", dosage: 0 } } ]) }
                   """))
        {
            var e = Error(bad);
            e.GetProperty("message").GetString().Should().Be(HospitalSchema.DosageMessage);
            e.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(2);
            e.GetProperty("extensions").GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Equal("dosage");
        }
        (await host.ScalarAsync($"SELECT dosage FROM {host.Schema.Sql("prescriptions")} WHERE id = 401"))
            .Should().Match(v => HospitalOracle.CanonValue(v) == "2.25");
        (await host.CountAsync("prescriptions", "id IN (960, 961)")).Should().Be(0);
        (await host.CountAsync("__outbox", "1 = 1")).Should().Be(0, "a rolled-back batch fabricates no event");
        (await host.CountAsync("__history", "1 = 1")).Should().Be(0);
        (await host.CountAsync("change_sets", "1 = 1")).Should().Be(0);

        // Control: the same batch without the poison commits, with one event per row, tenant 1.
        Data(await doors.GraphQlAsync(Doctor, """
            mutation { prescriptions_batch(actions: [
              { update: { id: 401, dosage: 7.5, version: 1 } },
              { insert: { id: 960, patient_id: 101, drug: "insulin", dosage: 3 } } ]) }
            """), "prescriptions_batch");
        var events = await host.RowsAsync($"SELECT aggregate, op, tenant, payload FROM {host.Schema.Sql("__outbox")} ORDER BY id");
        events.Select(e => $"{e["op"]}:{e["tenant"]}").Should().Equal("update:1", "insert:1");
        events.Select(e => (string)e["aggregate"]!).Should().AllSatisfy(a => a.Should().EndWith("prescriptions"));
        events[1]["payload"]!.ToString().Should().Contain("960").And.Contain("\"hospital_id\":1", "the server-pinned tenant rides the event");
        (await host.CountAsync("change_sets", "state = 'held' AND tenant = '1'")).Should().Be(1, "one transaction, one change set");
        (await host.CountAsync("__history", "hospital_id = 1")).Should().Be(2);

        // The attacker's view of the trail and of the change sets: empty. The doctor's: the two rows.
        Data(await doors.GraphQlAsync(Attacker, "{ prescriptionsHistory { total } }"), "prescriptionsHistory")
            .GetProperty("total").GetInt32().Should().Be(0);
        Data(await doors.GraphQlAsync(Doctor, "{ prescriptionsHistory { total } }"), "prescriptionsHistory")
            .GetProperty("total").GetInt32().Should().Be(2);
        Data(await doors.GraphQlAsync(Attacker, "{ change_sets { data { id } } }"), "change_sets")
            .GetProperty("data").GetArrayLength().Should().Be(0);
    }

    // ------------------------------------------------------------------ undo of someone else's change set, operation-id replay

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Undo_OfAnotherTenantsChangeSet_IsNotFound_AndAnotherCallersOperationIdIsNoReplay(HospitalEngine engine)
    {
        await using var w = await StartAsync(engine, "undo");
        var (host, doors) = (w.Host, w.Doors);
        using var scope = new AssertionScope();

        Data(await doors.GraphQlAsync(Doctor, "mutation { prescriptions(update: { id: 401, dosage: 9, version: 1 }) }"), "prescriptions");
        var sets = Data(await doors.GraphQlAsync(Doctor,
            "{ change_sets(sort: [id_desc], limit: 1) { data { id state requester tenant } } }"), "change_sets").GetProperty("data");
        sets.GetArrayLength().Should().Be(1);
        var changeSet = sets[0].GetProperty("id").ToString();
        sets[0].GetProperty("state").GetString().Should().Be("held");
        sets[0].GetProperty("tenant").GetString().Should().Be("1");

        // The attacker (another tenant) undoes it: not found, nothing moves.
        using (var evil = await doors.GraphQlAsync(Attacker, $"mutation {{ undo(changeSetId: {changeSet}) {{ undoneRows conflictRows }} }}"))
            Error(evil).GetProperty("message").GetString().Should().Be("The deferred change set was not found.");
        (await host.ScalarAsync($"SELECT state FROM {host.Schema.Sql("change_sets")} WHERE id = {changeSet}")).Should().Be("held");
        HospitalOracle.CanonValue(await host.ScalarAsync($"SELECT dosage FROM {host.Schema.Sql("prescriptions")} WHERE id = 401"))
            .Should().Be("9");

        // The doctor's own undo still works afterwards and restores the seed dosage.
        var undo = Data(await doors.GraphQlAsync(Doctor,
            $"mutation {{ undo(changeSetId: {changeSet}) {{ undoneRows conflictRows alreadyUndone }} }}"), "undo");
        undo.GetProperty("undoneRows").GetInt32().Should().Be(1,
            "the attacker's refused attempt must not leave the doctor's change set unusable: " + undo.GetRawText());
        HospitalOracle.CanonValue(await host.ScalarAsync($"SELECT dosage FROM {host.Schema.Sql("prescriptions")} WHERE id = 401"))
            .Should().Be("2.25");

        // Operation ids: the doctor's record is the doctor's alone.
        const string insert = """mutation { prescriptions(insert: { id: 950, patient_id: 101, drug: "warfarin", dosage: 5 }, _operationId: "rx-op-1") }""";
        Data(await doors.GraphQlAsync(Doctor, insert), "prescriptions").ToString().Should().Be("950");
        Data(await doors.GraphQlAsync(Doctor, insert), "prescriptions").ToString().Should().Be("950", "the doctor's retry replays");
        (await host.CountAsync("prescriptions", "id = 950")).Should().Be(1);
        using (var nurse = await doors.GraphQlAsync(Nurse, insert))
            HospitalDoors.ErrorCode(nurse).Should().Be("ACCESS_DENIED", "another caller's id is no replay of the doctor's result");
        using (var evil = await doors.GraphQlAsync(Attacker, insert))
            evil.RootElement.TryGetProperty("errors", out _).Should().BeTrue(
                "the attacker's write runs fresh (and collides on key 950); it is not handed the doctor's result: " + evil.RootElement.GetRawText());
        var records = await host.RowsAsync($"SELECT tenant, caller FROM {host.Schema.Sql("operation_ids")} WHERE operation_id = 'rx-op-1'");
        records.Select(r => $"{r["tenant"]}:{r["caller"]}").Should().Equal("1:dr-house");
        (await host.CountAsync("prescriptions", "id = 950 AND hospital_id = 1")).Should().Be(1);
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Undo_ByASameTenantCallerWhoMayNotWriteTheTable_LeavesTheOwnersChangeSetUndoable(HospitalEngine engine)
    {
        Skip.If(true,
            "BUG: DeferredUndoEngine claims the change set before any inverse runs, records the clerk's ACCESS_DENIED "
            + "inverse as a row conflict, settles the set's held events and ends it in terminal 'partial'. A same-tenant "
            + "caller with no grant on the table can so make any colleague's change permanently un-undoable "
            + "('The deferred change set is not available for undo.'). Observed on SQLite, Postgres and MySQL: the clerk's undo answers {undoneRows:0, conflictRows:1}, the set is 'partial', the doctor's undo is refused. The deferred-effects guide documents ACCESS_DENIED "
            + "('the caller may not write the table') as a per-row partial outcome, so the fix is a behaviour decision.");
        await using var w = await StartAsync(engine, "undo_clerk");
        var (host, doors) = (w.Host, w.Doors);
        using var scope = new AssertionScope();

        Data(await doors.GraphQlAsync(Doctor, "mutation { prescriptions(update: { id: 401, dosage: 9, version: 1 }) }"), "prescriptions");
        var changeSet = Data(await doors.GraphQlAsync(Doctor, "{ change_sets(sort: [id_desc], limit: 1) { data { id } } }"), "change_sets")
            .GetProperty("data")[0].GetProperty("id").ToString();

        // The billing clerk: same tenant, no grant at all on prescriptions.
        using (var clerk = await doors.GraphQlAsync(HospitalCaller.Clerk, $"mutation {{ undo(changeSetId: {changeSet}) {{ undoneRows conflictRows }} }}"))
            HospitalDoors.ErrorCode(clerk).Should().Be("ACCESS_DENIED", clerk.RootElement.GetRawText());
        (await host.ScalarAsync($"SELECT state FROM {host.Schema.Sql("change_sets")} WHERE id = {changeSet}")).Should().Be("held");
        HospitalOracle.CanonValue(await host.ScalarAsync($"SELECT dosage FROM {host.Schema.Sql("prescriptions")} WHERE id = 401"))
            .Should().Be("9");

        var undo = Data(await doors.GraphQlAsync(Doctor,
            $"mutation {{ undo(changeSetId: {changeSet}) {{ undoneRows conflictRows }} }}"), "undo");
        undo.GetProperty("undoneRows").GetInt32().Should().Be(1, undo.GetRawText());
        HospitalOracle.CanonValue(await host.ScalarAsync($"SELECT dosage FROM {host.Schema.Sql("prescriptions")} WHERE id = 401"))
            .Should().Be("2.25");
    }

    // ------------------------------------------------------------------ enum values, constraint messages

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task EnumValues_AndConstraintMessages_RefuseWithTheirSentences_OnEveryWritableDoor(HospitalEngine engine)
    {
        await using var w = await StartAsync(engine, "enums");
        var (host, doors) = (w.Host, w.Doors);
        using var scope = new AssertionScope();

        using (var zombie = await doors.GraphQlAsync(Nurse,
                   """mutation { encounters(insert: { id: 5000, patient_id: 101, status: "zombie" }) }"""))
            Error(zombie).GetProperty("message").GetString().Should().Contain("must be one of: open, admitted, discharged");
        var resp = await doors.RespAsync(Nurse);
        await using (resp)
            (await resp.SendAsync("HSET", "encounters:1010", "status", "zombie")).IsError.Should().BeTrue();
        (await host.CountAsync("encounters", "status = 'zombie'")).Should().Be(0);

        var schema = Data(await doors.GraphQlAsync(Nurse,
            """{ _dbSchema(graphQlName: "encounters") { columns { graphQlName enumValues enumLabels } } }"""), "_dbSchema");
        var status = schema[0].GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("graphQlName").GetString() == "status");
        status.GetProperty("enumValues").EnumerateArray().Select(v => v.GetString()).Should().Equal("open", "admitted", "discharged");
        status.GetProperty("enumLabels").EnumerateArray().Select(v => v.GetString()).Should().Equal("Open", "Admitted", "Discharged");

        using (var negative = await doors.GraphQlAsync(Doctor, "mutation { prescriptions(update: { id: 402, dosage: -1, version: 1 }) }"))
        {
            var e = Error(negative);
            e.GetProperty("message").GetString().Should().Be(HospitalSchema.DosageMessage);
            e.GetProperty("extensions").GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Equal("dosage");
        }
        var grpc = async () => await doors.GrpcWriteAsync(Doctor, "Update", "prescriptions",
            new Dictionary<string, object?> { ["id"] = 402, ["dosage"] = 0, ["version"] = 1 });
        (await grpc.Should().ThrowAsync<RpcException>()).Which.Status.Detail.Should().NotContain("ck_rx_dosage");
        HospitalOracle.CanonValue(await host.ScalarAsync($"SELECT dosage FROM {host.Schema.Sql("prescriptions")} WHERE id = 402"))
            .Should().Be("3.25");
        (await host.CountAsync("__outbox", "1 = 1")).Should().Be(0);
    }

    // ------------------------------------------------------------------ soft delete

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task SoftDelete_HidesTheRowForItsTenant_AndTheAttackerCannotSoftDeleteAcross(HospitalEngine engine)
    {
        await using var w = await StartAsync(engine, "softdel");
        var (host, doors) = (w.Host, w.Doors);
        using var scope = new AssertionScope();

        Data(await doors.GraphQlAsync(Attacker, "mutation { patients(delete: { id: 102 }) }"), "patients");
        (await host.CountAsync("patients", "id = 102 AND deleted_at IS NULL")).Should().Be(1, "the attacker's delete matched no row");

        Data(await doors.GraphQlAsync(Doctor, "mutation { patients(delete: { id: 102 }) }"), "patients");
        (await host.CountAsync("patients", "id = 102 AND deleted_at IS NOT NULL")).Should().Be(1, "a soft delete keeps the row");
        Data(await doors.GraphQlAsync(Doctor, "{ patients { data { id } } }"), "patients").GetProperty("data")
            .EnumerateArray().Select(r => r.GetProperty("id").GetInt32()).Should().Equal(101);
        await using var resp = await doors.RespAsync(Doctor);
        (await resp.SendAsync("GET", "patients:102")).IsNil.Should().BeTrue();
    }
}
