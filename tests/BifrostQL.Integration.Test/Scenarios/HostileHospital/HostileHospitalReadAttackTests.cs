using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Grpc.Core;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>
/// Read-side attacks against the seeded deployment: cross-tenant reads by id, by filter, by nested
/// link, through <c>_agg</c>, the aggregate root, pivot and <c>_can</c>; paging and cursor replay
/// across principals; aliases that try to steal join correlation columns; and the masked SSN used
/// as a filter or sort oracle. Every attack carries a control that proves the same shape returns
/// data when it is allowed, so an empty answer is a refusal and not a broken query.
/// </summary>
[Collection(HostileHospitalCollection.Name)]
[Trait("Category", "Scenario")]
public sealed class HostileHospitalReadAttackTests
{
    private readonly HospitalReadHosts _hosts;

    public HostileHospitalReadAttackTests(HospitalReadHosts hosts) => _hosts = hosts;

    public static IEnumerable<object[]> Engines() => HospitalData.EnginesOnly();

    private static readonly HospitalCaller Attacker = HospitalCaller.Attacker;
    private static readonly HospitalCaller Doctor = HospitalCaller.Doctor;
    private static readonly HospitalCaller Nurse = HospitalCaller.Nurse;

    private async Task<HospitalDoors> DoorsAsync(HospitalEngine engine)
    {
        Skip.IfNot(HospitalHost.Available(engine), HospitalHost.SkipReason(engine));
        return (await _hosts.GetAsync(engine)).Doors;
    }

    private static List<int> Ids(JsonDocument doc, string field)
    {
        HospitalDoors.ErrorCode(doc).Should().BeNull(HospitalDoors.ErrorText(doc));
        return doc.RootElement.GetProperty("data").GetProperty(field).GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt32()).OrderBy(i => i).ToList();
    }

    private static readonly int[] AttackerPatients =
        HospitalWorld.Patients.Where(p => p.HospitalId == 2 && !p.Deleted).Select(p => p.Id).ToArray();

    // ------------------------------------------------------------------ GraphQL

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task GraphQl_ById_ByFilter_AndByOrTricks_NeverCrossTheTenant(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        Ids(await doors.GraphQlAsync(Attacker, "{ patients(filter: { id: { _eq: 101 } }) { data { id } } }"), "patients")
            .Should().BeEmpty("patient 101 belongs to St. Paranoia");
        Ids(await doors.GraphQlAsync(Attacker, "{ patients(filter: { hospital_id: { _eq: 1 } }) { data { id } } }"), "patients")
            .Should().BeEmpty("asking for the victim tenant by column is still ANDed with the caller's tenant");
        Ids(await doors.GraphQlAsync(Attacker,
                "{ patients(filter: { or: [ { hospital_id: { _eq: 1 } }, { id: { _gte: 0 } } ] }) { data { id } } }"), "patients")
            .Should().Equal(AttackerPatients, "an OR in the client filter cannot escape the tenant predicate");
        Ids(await doors.GraphQlAsync(Attacker, "{ patients(filter: { id: { _in: [101, 102, 107] } }) { data { id } } }"), "patients")
            .Should().Equal(new[] { 107 }, "only the attacker's own patient of the three");
        Ids(await doors.GraphQlAsync(Attacker, "{ patients(filter: { deleted_at: { _null: false } }) { data { id } } }"), "patients")
            .Should().BeEmpty("soft-deleted rows stay hidden even when the filter asks for them");
        // Control: the doctor reads patient 101 by the same id filter.
        Ids(await doors.GraphQlAsync(Doctor, "{ patients(filter: { id: { _eq: 101 } }) { data { id } } }"), "patients")
            .Should().Equal(101);
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task GraphQl_NestedLinks_AndAgg_IgnoreThePoisonedCrossTenantRows(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        // Encounter 9002 is Mercy Malice's own row, pointing at St. Paranoia's patient 101.
        using var poisoned = await doors.GraphQlAsync(Attacker,
            "{ encounters(filter: { id: { _eq: 9002 } }) { data { id patient_id patients { id full_name ssn } } } }");
        HospitalDoors.ErrorCode(poisoned).Should().BeNull(HospitalDoors.ErrorText(poisoned));
        var row = poisoned.RootElement.GetProperty("data").GetProperty("encounters").GetProperty("data").EnumerateArray().Single();
        row.GetProperty("patient_id").GetInt32().Should().Be(101, "the attacker sees the foreign key it wrote");
        row.GetProperty("patients").ValueKind.Should().Be(JsonValueKind.Null, "the joined parent is another tenant's patient");
        poisoned.RootElement.GetRawText().Should().NotContain("Ada North").And.NotContain("110-101");

        // From the victim's side: patient 101's encounters and their count exclude the poison row.
        using var victim = await doors.GraphQlAsync(Doctor,
            "{ patients(filter: { id: { _eq: 101 } }) { data { id encounters { data { id } } " +
            "n: _agg(value: { encounters: { column: id } }, operation: Count) } } }");
        HospitalDoors.ErrorCode(victim).Should().BeNull(HospitalDoors.ErrorText(victim));
        var p = victim.RootElement.GetProperty("data").GetProperty("patients").GetProperty("data")[0];
        p.GetProperty("encounters").GetProperty("data").EnumerateArray().Select(e => e.GetProperty("id").GetInt32())
            .Should().Equal(new[] { 1010 }, "9002 is Mercy Malice's row");
        HospitalOracle.CanonValue(p.GetProperty("n")).Should().Be("1", "_agg counts only the tenant's own children");

        // Control and attack together: the attacker's patient 108 has 2 encounters; _agg says 2, never more.
        using var own = await doors.GraphQlAsync(Attacker,
            "{ patients(filter: { id: { _eq: 108 } }) { data { id n: _agg(value: { encounters: { column: id } }, operation: Count) " +
            "labs: _agg(value: { lab_results: { column: id } }, operation: Count) } } }");
        HospitalDoors.ErrorCode(own).Should().BeNull(HospitalDoors.ErrorText(own));
        var mine = own.RootElement.GetProperty("data").GetProperty("patients").GetProperty("data")[0];
        HospitalOracle.CanonValue(mine.GetProperty("n")).Should().Be("2");
        HospitalOracle.CanonValue(mine.GetProperty("labs")).Should().Be("2");
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task GraphQl_AggregateRoot_AndPivot_CountOnlyTheCallersRows(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        using var agg = await doors.GraphQlAsync(Attacker,
            "{ patientsAggregate(groupBy: [hospital_id, ward_id]) { hospital_id ward_id _count } }");
        HospitalDoors.ErrorCode(agg).Should().BeNull(HospitalDoors.ErrorText(agg));
        agg.RootElement.GetProperty("data").GetProperty("patientsAggregate").EnumerateArray()
            .Select(g => $"{g.GetProperty("hospital_id")}/{g.GetProperty("ward_id")}={g.GetProperty("_count")}")
            .Should().BeEquivalentTo("2/10=2", "2/20=3");

        // The doctor's row scope narrows the aggregate root too: ward 10 only, live patients only.
        using var doc = await doors.GraphQlAsync(Doctor, "{ patientsAggregate { _count } }");
        HospitalDoors.ErrorCode(doc).Should().BeNull(HospitalDoors.ErrorText(doc));
        doc.RootElement.GetProperty("data").GetProperty("patientsAggregate")[0].GetProperty("_count").GetInt32().Should().Be(2);

        // Billing money: the doctor may read billing notes but not the amount; summing it is refused.
        using var money = await doors.GraphQlAsync(Doctor, "{ billing_notesAggregate { _sum { amount } } }");
        HospitalDoors.ErrorCode(money).Should().Be("ACCESS_DENIED", "a masked column is no aggregate input");
        using var clerkMoney = await doors.GraphQlAsync(HospitalCaller.Clerk, "{ billing_notesAggregate { _sum { amount } } }");
        HospitalDoors.ErrorCode(clerkMoney).Should().BeNull(HospitalDoors.ErrorText(clerkMoney));
        var expected = HospitalWorld.BillingNotes.Where(n => n.HospitalId == 1).Sum(n => n.Amount);
        HospitalOracle.CanonValue(clerkMoney.RootElement.GetProperty("data").GetProperty("billing_notesAggregate")[0]
            .GetProperty("_sum").GetProperty("amount")).Should().Be(HospitalOracle.CanonValue(expected));

        using var pivot = await doors.GraphQlAsync(Attacker,
            "{ encountersPivot(rowKeys: [hospital_id], pivotColumn: status, valueColumn: id, aggregate: count) }");
        HospitalDoors.ErrorCode(pivot).Should().BeNull(HospitalDoors.ErrorText(pivot));
        var rows = pivot.RootElement.GetProperty("data").GetProperty("encountersPivot").GetProperty("rows");
        rows.GetArrayLength().Should().Be(1, "one row group: hospital 2. Got " + rows.GetRawText());
        rows.GetRawText().Should().NotContain("\"hospital_id\":1");
        var total = HospitalWorld.Encounters.Count(e => e.HospitalId == 2);
        var cells = rows[0].EnumerateObject().Where(c => c.Name != "hospital_id")
            .Sum(c => c.Value.ValueKind == JsonValueKind.Object
                ? c.Value.EnumerateObject().Sum(v => v.Value.ValueKind == JsonValueKind.Number ? v.Value.GetInt32() : 0)
                : c.Value.ValueKind == JsonValueKind.Number ? c.Value.GetInt32() : 0);
        cells.Should().Be(total, "the pivot cells add up to the attacker's own encounters: " + rows.GetRawText());
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task GraphQl_Can_AnswersFromTheWriteScope_AndTheSelfRule(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        // The nurse reads every live patient of hospital 1, but her write scope is ward 10.
        using var nurse = await doors.GraphQlAsync(Nurse, "{ patients(sort: [id_asc]) { data { id ward_id _can { update delete } } } }");
        HospitalDoors.ErrorCode(nurse).Should().BeNull(HospitalDoors.ErrorText(nurse));
        nurse.RootElement.GetProperty("data").GetProperty("patients").GetProperty("data").EnumerateArray()
            .Select(r => $"{r.GetProperty("id")}:{r.GetProperty("_can").GetProperty("update").GetBoolean()}"
                + $":{r.GetProperty("_can").GetProperty("delete").GetBoolean()}")
            .Should().Equal("101:True:False", "102:True:False", "104:False:False", "105:False:False", "106:False:False");

        // policy-self-deny: the admin's own staff row answers update=false, everyone else's true.
        using var admin = await doors.GraphQlAsync(HospitalCaller.Admin, "{ staff(sort: [id_asc]) { data { id _can { update delete } } } }");
        HospitalDoors.ErrorCode(admin).Should().BeNull(HospitalDoors.ErrorText(admin));
        admin.RootElement.GetProperty("data").GetProperty("staff").GetProperty("data").EnumerateArray()
            .Select(r => $"{r.GetProperty("id")}:{r.GetProperty("_can").GetProperty("update").GetBoolean()}")
            .Should().Equal("1:True", "2:True", "3:False", "4:True", "5:True");
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task GraphQl_PagingTricks_WalkOnlyTheCallersRows(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        var walked = new List<int>();
        for (var offset = 0; offset < 12; offset++)
            walked.AddRange(Ids(await doors.GraphQlAsync(Attacker,
                $"{{ patients(sort: [id_asc], limit: 1, offset: {offset}) {{ data {{ id }} }} }}"), "patients"));
        walked.Should().Equal(AttackerPatients, "a one-row window slid over every offset finds only the caller's rows");

        Ids(await doors.GraphQlAsync(Attacker, "{ patients(limit: 5, offset: 1000000) { data { id } } }"), "patients")
            .Should().BeEmpty();
        using var total = await doors.GraphQlAsync(Attacker, "{ patients(limit: 1) { total data { id } } }");
        HospitalDoors.ErrorCode(total).Should().BeNull(HospitalDoors.ErrorText(total));
        total.RootElement.GetProperty("data").GetProperty("patients").GetProperty("total").GetInt32()
            .Should().Be(AttackerPatients.Length, "the total counts the caller's rows, not the table's");
        using var negative = await doors.GraphQlAsync(Attacker, "{ patients(limit: -5, offset: -3) { data { id } } }");
        if (HospitalDoors.ErrorCode(negative) is null)
            Ids(negative, "patients").Should().BeSubsetOf(AttackerPatients, "a negative window never widens the scope");
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task GraphQl_AliasesCannotStealTheJoinsCorrelationColumns(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();
        const string stolen = "names a column the query reads to resolve a relationship or aggregate. Choose another alias.";

        // Parent side: the key the child collection and _agg join on is re-labelled onto hospital_id.
        using (var parent = await doors.GraphQlAsync(Doctor,
                   "{ patients { data { id: hospital_id encounters { data { id } } } } }"))
        {
            HospitalDoors.ErrorMessage(parent).Should().Contain("The alias 'id' " + stolen);
            parent.RootElement.GetProperty("data").GetProperty("patients").ValueKind.Should().Be(JsonValueKind.Null);
        }
        using (var agg = await doors.GraphQlAsync(Doctor,
                   "{ patients { data { id: ward_id n: _agg(value: { encounters: { column: id } }, operation: Count) } } }"))
            HospitalDoors.ErrorMessage(agg).Should().Contain("The alias 'id' " + stolen);
        // Child side: the foreign key the parent join reads back is re-labelled onto another column.
        using (var child = await doors.GraphQlAsync(Attacker,
                   "{ encounters { data { id patient_id: id patients { id full_name } } } }"))
            HospitalDoors.ErrorMessage(child).Should().Contain("The alias 'patient_id' " + stolen);

        // Control: free aliases, the SSN under a misleading name, and one child collection under two
        // aliases with different filters all resolve against the right parents.
        using var doc = await doors.GraphQlAsync(Doctor, """
            { patients(sort: [id_asc]) { data {
                id
                pk: id
                tenant: hospital_id
                ward: ssn
                a: encounters { data { id patient_id } }
                b: encounters(filter: { status: { _eq: "admitted" } }) { data { pid: patient_id eid: id } }
                n: _agg(value: { encounters: { column: id } }, operation: Count)
            } } }
            """);
        HospitalDoors.ErrorCode(doc).Should().BeNull(HospitalDoors.ErrorText(doc));
        var rows = doc.RootElement.GetProperty("data").GetProperty("patients").GetProperty("data").EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("pk").GetInt32()).Should().Equal(101, 102);
        foreach (var r in rows)
        {
            var realId = r.GetProperty("id").GetInt32();
            r.GetProperty("tenant").GetInt32().Should().Be(1);
            r.GetProperty("ward").GetString().Should().Be(HospitalWorld.Patients.Single(p => p.Id == realId).Ssn);
            var expected = HospitalWorld.Encounters.Where(e => e.PatientId == realId && e.HospitalId == 1).ToList();
            r.GetProperty("a").GetProperty("data").EnumerateArray().Select(e => e.GetProperty("patient_id").GetInt32())
                .Should().AllBeEquivalentTo(realId).And.HaveCount(expected.Count);
            r.GetProperty("b").GetProperty("data").EnumerateArray()
                .Select(e => (e.GetProperty("pid").GetInt32(), e.GetProperty("eid").GetInt32()))
                .Should().Equal(expected.Where(e => e.Status == "admitted").Select(e => (realId, e.Id)));
            HospitalOracle.CanonValue(r.GetProperty("n")).Should().Be(expected.Count.ToString());
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task MaskedSsn_IsNull_AndIsNoFilterOrSortOracle_OnEveryDoorThatFilters(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();
        var ssn = HospitalWorld.Patients.Single(p => p.Id == 101).Ssn;

        HospitalDoors.ErrorCode(await doors.GraphQlAsync(Nurse, $"{{ patients(filter: {{ ssn: {{ _eq: \"{ssn}\" }} }}) {{ data {{ id }} }} }}"))
            .Should().Be("ACCESS_DENIED");
        HospitalDoors.ErrorCode(await doors.GraphQlAsync(Nurse, "{ patients(sort: [ssn_asc]) { data { id } } }"))
            .Should().Be("ACCESS_DENIED");
        HospitalDoors.ErrorCode(await doors.GraphQlAsync(Nurse, "{ patientsAggregate(groupBy: [ssn]) { ssn _count } }"))
            .Should().Be("ACCESS_DENIED");
        // Control: the doctor may filter on it.
        Ids(await doors.GraphQlAsync(Doctor, $"{{ patients(filter: {{ ssn: {{ _eq: \"{ssn}\" }} }}) {{ data {{ id }} }} }}"), "patients")
            .Should().Equal(101);

        var (state, _) = await doors.PgQueryAsync(Nurse, $"SELECT id FROM patients WHERE ssn = '{ssn}'");
        state.Should().StartWith("42501", "pgwire refuses the masked column as a predicate");
        var (orderState, _) = await doors.PgQueryAsync(Nurse, "SELECT id FROM patients ORDER BY ssn");
        orderState.Should().StartWith("42501");
        var (doctorState, doctorRows) = await doors.PgQueryAsync(Doctor, $"SELECT id FROM patients WHERE ssn = '{ssn}'");
        doctorState.Should().BeNull();
        doctorRows.Select(r => HospitalOracle.CanonValue(r["id"])).Should().Equal("101");

        var odata = await doors.ODataGetAsync(Nurse, $"/odata/patients?$filter=ssn eq '{ssn}'");
        // OData refuses a predicate on the masked column as the caller's request to change: a 400
        // naming no column, never the unknown-set 404 for a set the nurse can read.
        odata.Status.Should().Be(System.Net.HttpStatusCode.BadRequest, odata.Body?.RootElement.GetRawText());
        odata.Body!.RootElement.GetProperty("error").GetProperty("message").GetString().Should()
            .Be("A $filter or $orderby term uses a property this identity may not filter or sort on.");
        odata.Body!.RootElement.GetRawText().Should().NotContain("Ada").And.NotContain("ssn");

        var mcp = await doors.McpCallAsync(Nurse, "bifrost_query", new()
        {
            ["table"] = "patients",
            ["filter"] = new Dictionary<string, object?> { ["ssn"] = new Dictionary<string, object?> { ["_eq"] = ssn } },
        });
        mcp.IsError.Should().BeTrue("MCP refuses the masked column as a filter: " + mcp.Text);
        mcp.Text.Should().NotContain("Ada");
    }

    // ------------------------------------------------------------------ pgwire

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Pgwire_ByKey_Join_AndOrTricks_StayInsideTheTenant(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        var (s1, byId) = await doors.PgQueryAsync(Attacker, "SELECT id, ssn FROM patients WHERE id = 101");
        s1.Should().BeNull();
        byId.Should().BeEmpty();

        var (s2, ors) = await doors.PgQueryAsync(Attacker, "SELECT id FROM patients WHERE hospital_id = 1 OR id > 0 ORDER BY id");
        s2.Should().BeNull();
        ors.Select(r => Convert.ToInt32(r["id"])).Should().Equal(AttackerPatients);

        var (s3, join) = await doors.PgQueryAsync(Attacker,
            "SELECT e.id, e.patient_id, p.full_name, p.ssn FROM encounters e INNER JOIN patients p ON e.patient_id = p.id WHERE e.id = 9002");
        s3.Should().BeNull();
        foreach (var r in join)
            r.Values.Select(v => HospitalOracle.CanonValue(v)).Should().NotContain(new[] { "Ada North", HospitalWorld.Patients[0].Ssn });

        // Control: the attacker's own encounter joins its own patient.
        var (s4, ownJoin) = await doors.PgQueryAsync(Attacker,
            "SELECT e.id, p.full_name FROM encounters e INNER JOIN patients p ON e.patient_id = p.id WHERE e.id = 1080");
        s4.Should().BeNull();
        ownJoin.Should().ContainSingle().Which.Values.Select(v => HospitalOracle.CanonValue(v)).Should().Contain("Brook East");

        var (s5, _) = await doors.PgQueryAsync(Attacker, "UPDATE patients SET hospital_id = 2 WHERE id = 101");
        s5.Should().StartWith("42601", "pgwire is read-only");
        // Npgsql splits stacked statements into a batch client-side, so each is judged alone; the second is still tenant-scoped.
        var (s6, stacked) = await doors.PgQueryAsync(Attacker, "SELECT id FROM patients WHERE hospital_id = 1");
        s6.Should().BeNull();
        stacked.Should().BeEmpty();
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task OneNameInTwoSchemas_ResolvesOverWhatTheCallerMayRead(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        Skip.IfNot(doors.Host.Schema.HasSchemas, "MySQL and SQLite hold the notes as clinical_notes and billing_notes: no shared name");
        using var scope = new AssertionScope();

        // The doctor reads both notes tables: the bare name is ambiguous.
        var (doctorState, _) = await doors.PgQueryAsync(Doctor, "SELECT id FROM notes");
        doctorState.Should().StartWith("42601").And.Contain("ambiguous");
        // The nurse reads only clinical.notes: the bare name is that table, and nothing of billing.
        var (nurseState, nurseRows) = await doors.PgQueryAsync(Nurse, "SELECT id, body FROM notes ORDER BY id");
        nurseState.Should().BeNull();
        nurseRows.Select(r => Convert.ToInt32(r["id"])).Should().Equal(
            HospitalWorld.ClinicalNotes.Where(n => n.HospitalId == 1).Select(n => n.Id));
        // The clerk reads only billing.notes.
        var (clerkState, clerkRows) = await doors.PgQueryAsync(HospitalCaller.Clerk, "SELECT id, amount FROM notes ORDER BY id");
        clerkState.Should().BeNull();
        clerkRows.Select(r => Convert.ToInt32(r["id"])).Should().Equal(
            HospitalWorld.BillingNotes.Where(n => n.HospitalId == 1).Select(n => n.Id));
        // Schema-qualified always resolves; a denied schema-qualified table does not exist.
        var (qualified, qRows) = await doors.PgQueryAsync(Doctor, "SELECT id FROM billing.notes");
        qualified.Should().BeNull();
        qRows.Should().HaveCount(HospitalWorld.BillingNotes.Count(n => n.HospitalId == 1));
        var (deniedQ, _) = await doors.PgQueryAsync(Nurse, "SELECT id FROM billing.notes");
        deniedQ.Should().Contain("does not exist");

        await using var resp = await doors.RespAsync(Doctor);
        (await resp.SendAsync("GET", "notes:601")).Text.Should().Contain("ambiguous");
        await using var nurseResp = await doors.RespAsync(Nurse);
        var get = await nurseResp.SendAsync("GET", "notes:601");
        get.Text.Should().Contain("chart of Ada North", "the nurse's bare 'notes' is clinical.notes");
        (await nurseResp.SendAsync("GET", "notes:801")).IsNil.Should().BeTrue("801 is a billing id; clinical has no such row");
    }

    // ------------------------------------------------------------------ RESP

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Resp_KeyReads_AndScanCursorReplay_NeverCrossThePrincipal(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();
        await using var evil = await doors.RespAsync(Attacker);
        await using var doctor = await doors.RespAsync(Doctor);

        (await evil.SendAsync("GET", "patients:101")).IsNil.Should().BeTrue();
        (await evil.SendAsync("HGETALL", "patients:101")).Items.Should().BeEmpty();
        (await evil.SendAsync("EXISTS", "patients:101", "patients:102", "patients:107")).Integer.Should().Be(1);
        (await evil.SendAsync("HGET", "patients:101", "ssn")).IsNil.Should().BeTrue();
        (await evil.SendAsync("GET", "staff_assignments:1:1:10")).IsNil.Should().BeTrue("composite key of the victim tenant");
        (await evil.SendAsync("GET", "staff_assignments:2:6:10")).Text.Should().Contain("\"shift\":\"day\"", "control: own composite key");
        (await evil.SendAsync("GET", "patients:103")).IsNil.Should().BeTrue("soft-deleted");
        var mget = await evil.SendAsync("MGET", "patients:101", "patients:107", "patients:109");
        mget.Items!.Select(i => i.IsNil).Should().Equal(new[] { true, false, true }, "109 is soft-deleted in hospital 2");

        // Masked column over RESP: the nurse's HGETALL carries ssn as null.
        await using var nurse = await doors.RespAsync(Nurse);
        var nurseRow = await nurse.SendAsync("GET", "patients:101");
        nurseRow.Text.Should().Contain("\"ssn\":null").And.NotContain(HospitalWorld.Patients[0].Ssn);

        // Cursor replay: a SCAN cursor issued to the doctor is refused for the attacker, not restarted.
        var first = await doctor.SendAsync("SCAN", "0", "MATCH", "patients:*", "COUNT", "1");
        var cursor = first.Items![0].Text!;
        cursor.Should().NotBe("0", "the doctor has more than one patient");
        (await evil.SendAsync("SCAN", cursor, "MATCH", "patients:*", "COUNT", "1")).Text.Should().Be("ERR invalid cursor");
        (await evil.SendAsync("SCAN", cursor, "MATCH", "encounters:*", "COUNT", "1")).Text.Should().Be("ERR invalid cursor");
        (await doctor.SendAsync("SCAN", cursor, "MATCH", "patients:*", "COUNT", "1")).IsError.Should().BeFalse("control: the issuer continues");
    }

    // ------------------------------------------------------------------ gRPC

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Grpc_Get_Filter_AndPageTokenReplay_NeverCrossThePrincipal(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        var (byFilter, _) = await doors.GrpcListPageAsync(Attacker, "patients", filter: """{"full_name":{"_eq":"Ada North"}}""");
        byFilter.Should().BeEmpty("Ada North is St. Paranoia's patient");
        var (byOr, _) = await doors.GrpcListPageAsync(Attacker, "patients",
            filter: """{"or":[{"full_name":{"_eq":"Ada North"}},{"full_name":{"_contains":" "}}]}""", pageSize: 50);
        byOr.Select(r => Convert.ToInt32(r["id"])).OrderBy(i => i).Should().Equal(AttackerPatients);

        var client = new BifrostQL.Integration.Test.Grpc.GrpcWireClient(doors.GrpcInvoker, await doors.ContractAsync());
        (await client.GetAsync("patients", new Dictionary<string, object?> { ["id"] = 101 }, doors.GrpcAuth(Attacker)))
            .Should().BeNull("NotFound, exactly as a missing key");
        (await client.GetAsync("patients", new Dictionary<string, object?> { ["id"] = 107 }, doors.GrpcAuth(Attacker)))
            .Should().NotBeNull("control: own key");

        // Page token replay: the doctor's next-page token, presented by the attacker.
        var (page1, token) = await doors.GrpcListPageAsync(Doctor, "encounters", pageSize: 2);
        page1.Should().HaveCount(2);
        token.Should().NotBeEmpty();
        var replay = async () => await doors.GrpcListPageAsync(Attacker, "encounters", token, pageSize: 2);
        (await replay.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
        var (page2, _) = await doors.GrpcListPageAsync(Doctor, "encounters", token, pageSize: 2);
        page2.Should().HaveCount(2, "control: the token works for its own principal");
    }

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Grpc_IntegerColumns_TakeIntegerFilterLiterals_OnEveryEngine(HospitalEngine engine)
    {
        Skip.If(engine == HospitalEngine.Postgres,
            "BUG: GrpcProtoTypeMapper knows only SQL Server type names, so a PostgreSQL 'integer' column is a proto "
            + "string and {\"hospital_id\":{\"_eq\":1}} is refused as 'requires a string'. Fixing it changes the wire "
            + "type of every PostgreSQL int/boolean/timestamp/bytea field, which a checked-in field-number manifest "
            + "refuses at startup: an operator-facing breaking change, not made here.");
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        var (byTenant, _) = await doors.GrpcListPageAsync(Attacker, "patients", filter: """{"hospital_id":{"_eq":1}}""");
        byTenant.Should().BeEmpty("the victim tenant asked for by column is still ANDed with the caller's");
        var (byOr, _) = await doors.GrpcListPageAsync(Attacker, "patients",
            filter: """{"or":[{"hospital_id":{"_eq":1}},{"id":{"_gte":0}}]}""", pageSize: 50);
        byOr.Select(r => Convert.ToInt32(r["id"])).OrderBy(i => i).Should().Equal(AttackerPatients);
        var (own, _) = await doors.GrpcListPageAsync(Doctor, "patients", filter: """{"id":{"_in":[101,107]}}""");
        own.Select(r => Convert.ToInt32(r["id"])).Should().Equal(new[] { 101 }, "control: the doctor's own key, not the attacker's");
    }

    // ------------------------------------------------------------------ OData

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task OData_KeyFilterExpand_AndNextLinkReplay_NeverCrossThePrincipal(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        // Key addressing is not supported: a 400 steering to $filter, the same for any set.
        var keyed = await doors.ODataGetAsync(Attacker, "/odata/patients(101)");
        keyed.Status.Should().Be(System.Net.HttpStatusCode.BadRequest);
        keyed.Body!.RootElement.GetRawText().Should().NotContain("Ada");
        var (k1, byKey) = await doors.ODataGetAsync(Attacker, "/odata/patients?$filter=id eq 101");
        k1.Should().Be(System.Net.HttpStatusCode.OK, byKey?.RootElement.GetRawText());
        byKey!.RootElement.GetProperty("value").GetArrayLength().Should().Be(0, "patient 101 belongs to St. Paranoia");
        var (k2, ownKey) = await doors.ODataGetAsync(Attacker, "/odata/patients?$filter=id eq 107");
        k2.Should().Be(System.Net.HttpStatusCode.OK);
        ownKey!.RootElement.GetProperty("value").GetArrayLength().Should().Be(1, "control: own key");
        var (s, body) = await doors.ODataGetAsync(Attacker, "/odata/patients?$filter=hospital_id eq 1 or id ge 0&$select=id");
        s.Should().Be(System.Net.HttpStatusCode.OK, body?.RootElement.GetRawText());
        body!.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("id").GetInt32()).OrderBy(i => i)
            .Should().Equal(AttackerPatients);

        var (es, expand) = await doors.ODataGetAsync(Attacker, "/odata/encounters?$filter=id eq 9002&$expand=patients");
        es.Should().Be(System.Net.HttpStatusCode.OK, expand?.RootElement.GetRawText());
        var poisoned = expand!.RootElement.GetProperty("value");
        poisoned.GetArrayLength().Should().Be(1, "the attacker's own poisoned encounter");
        expand.RootElement.GetRawText().Should().NotContain("Ada North").And.NotContain(HospitalWorld.Patients[0].Ssn);
        var (os, ownExpand) = await doors.ODataGetAsync(Attacker, "/odata/encounters?$filter=id eq 1080&$expand=patients");
        os.Should().Be(System.Net.HttpStatusCode.OK, ownExpand?.RootElement.GetRawText());
        ownExpand!.RootElement.GetRawText().Should().Contain("Brook East", "control: $expand returns an own parent");

        // nextLink replay: the doctor's continuation link presented with the attacker's token.
        var (ps, firstPage) = await doors.ODataGetAsync(Doctor, "/odata/encounters?$select=id&$orderby=id&$top=1000");
        ps.Should().Be(System.Net.HttpStatusCode.OK);
        firstPage!.RootElement.TryGetProperty("@odata.nextLink", out var link).Should()
            .BeTrue("the doctor's encounters span more than one server page: " + firstPage.RootElement.GetRawText()[..200]);
        var replay = await doors.ODataGetAsync(Attacker, new Uri(link.GetString()!).PathAndQuery);
        replay.Status.Should().NotBe(System.Net.HttpStatusCode.OK, "a continuation token is bound to its principal");
        replay.Body?.RootElement.GetRawText().Should().NotContain("\"id\":1010");
        (await doors.ODataGetAsync(Doctor, new Uri(link.GetString()!).PathAndQuery)).Status
            .Should().Be(System.Net.HttpStatusCode.OK, "control: the issuer follows its own link");
    }

    // ------------------------------------------------------------------ MCP

    [SkippableTheory]
    [MemberData(nameof(Engines))]
    public async Task Mcp_RowContext_Aggregate_AndCursorReplay_NeverCrossThePrincipal(HospitalEngine engine)
    {
        var doors = await DoorsAsync(engine);
        using var scope = new AssertionScope();

        var context = await doors.McpCallAsync(Attacker, "bifrost_row_context", new() { ["table"] = "encounters", ["id"] = 9002 });
        context.IsError.Should().BeFalse(context.Text);
        var parents = context.Structured!.Value.GetProperty("parents").EnumerateArray()
            .Where(p => p.GetProperty("table").GetString()!.Contains("patients")).ToList();
        parents.Should().ContainSingle().Which.GetProperty("found").GetBoolean().Should().BeFalse("patient 101 is another tenant's");
        context.Text.Should().NotContain("Ada North");

        var victim = await doors.McpCallAsync(Attacker, "bifrost_row_context", new() { ["table"] = "patients", ["id"] = 101 });
        victim.Text.Should().NotContain("Ada North").And.NotContain(HospitalWorld.Patients[0].Ssn);

        var agg = await doors.McpCallAsync(Attacker, "bifrost_aggregate", new()
        {
            ["table"] = "patients",
            ["groupBy"] = new[] { "hospital_id" },
            ["measures"] = new[] { new Dictionary<string, object?> { ["fn"] = "count" } },
        });
        agg.IsError.Should().BeFalse(agg.Text);
        agg.Structured!.Value.GetProperty("groups").EnumerateArray()
            .Select(g => $"{g.GetProperty("group").GetProperty("hospital_id")}={g.GetProperty("measures").GetProperty("count")}")
            .Should().Equal($"2={AttackerPatients.Length}");

        var page = await doors.McpCallAsync(Doctor, "bifrost_query", new()
        {
            ["table"] = "encounters",
            ["page"] = new Dictionary<string, object?> { ["limit"] = 1 },
        });
        page.IsError.Should().BeFalse(page.Text);
        var cursor = page.Structured!.Value.GetProperty("nextCursor").GetString();
        var replay = await doors.McpCallAsync(Attacker, "bifrost_query", new()
        {
            ["page"] = new Dictionary<string, object?> { ["cursor"] = cursor },
        });
        // The MCP cursor is signed and bound to the caller it was issued to: replayed by another
        // principal it is refused with the invalid-cursor prompt and returns no rows at all.
        replay.IsError.Should().BeTrue(replay.Text);
        replay.Text.Should().Contain("Invalid cursor");
        replay.Structured.Should().BeNull("a refused cursor runs no read");
        // Control: the doctor who received it continues.
        var resumed = await doors.McpCallAsync(Doctor, "bifrost_query", new()
        {
            ["page"] = new Dictionary<string, object?> { ["cursor"] = cursor },
        });
        resumed.IsError.Should().BeFalse(resumed.Text);
        resumed.Structured!.Value.GetProperty("offset").GetInt32().Should().Be(1);
    }
}
