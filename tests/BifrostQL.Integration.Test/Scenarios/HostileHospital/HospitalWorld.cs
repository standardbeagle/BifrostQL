using System.Globalization;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>
/// The seed data of the HostileHospital scenario, held as C# records so the oracle can compute
/// every caller's visible set without asking the database or BifrostQL. Two hospitals share ward
/// numbers, staff roles and even patient names, so only the tenant filter tells their rows apart.
/// <para>Hospital 2's tenant is hostile: its seed already carries rows that point at hospital 1's
/// keys (an encounter on patient 101, a lab result on patient 102), the shape a malicious tenant
/// writes to fish for joins that forget the tenant predicate.</para>
/// </summary>
internal static class HospitalWorld
{
    public const int Paranoia = 1;   // St. Paranoia General, the victim tenant
    public const int Malice = 2;     // Mercy Malice, the attacker's tenant

    public sealed record Staff(int Id, int HospitalId, string Subject, string Name, string Role, int PermissionLevel, int? WardId);
    public sealed record Assignment(int HospitalId, int StaffId, int WardId, string Shift);
    public sealed record Patient(int Id, int HospitalId, int WardId, string Name, string Ssn, bool Deleted);
    public sealed record Encounter(int Id, int HospitalId, int PatientId, string Status, string Reason);
    public sealed record Prescription(int Id, int HospitalId, int PatientId, string Drug, decimal Dosage);
    public sealed record LabResult(int Id, int HospitalId, int PatientId, string Test, decimal Value);
    public sealed record ClinicalNote(int Id, int HospitalId, int PatientId, string Body);
    public sealed record BillingNote(int Id, int HospitalId, int PatientId, decimal Amount, string Memo);

    public static readonly IReadOnlyList<Staff> StaffRows = new Staff[]
    {
        new(1, Paranoia, "dr-house", "Gregory House", "doctor", 3, 10),
        new(2, Paranoia, "nurse-ratched", "Mildred Ratched", "nurse", 2, 10),
        new(3, Paranoia, "admin-root", "Root Admin", "hospital_admin", 9, null),
        new(4, Paranoia, "clerk-bob", "Bob Ledger", "billing_clerk", 1, null),
        new(5, Paranoia, "dr-quinn", "Michaela Quinn", "doctor", 3, 20),
        new(6, Malice, "dr-evil", "Doctor Evil", "doctor,hospital_admin", 9, 10),
        new(7, Malice, "nurse-joy", "Joy Nurse", "nurse", 2, 10),
    };

    public static readonly IReadOnlyList<Assignment> Assignments = new Assignment[]
    {
        new(Paranoia, 1, 10, "day"), new(Paranoia, 1, 20, "night"), new(Paranoia, 2, 10, "day"),
        new(Paranoia, 5, 20, "day"), new(Malice, 6, 10, "day"), new(Malice, 6, 20, "night"),
        new(Malice, 7, 10, "night"),
    };

    public static readonly IReadOnlyList<Patient> Patients = BuildPatients();
    public static readonly IReadOnlyList<Encounter> Encounters = BuildEncounters();
    public static readonly IReadOnlyList<Prescription> Prescriptions = BuildPrescriptions();
    public static readonly IReadOnlyList<LabResult> LabResults = BuildLabResults();
    public static readonly IReadOnlyList<ClinicalNote> ClinicalNotes =
        Patients.Select(p => new ClinicalNote(500 + p.Id, p.HospitalId, p.Id, $"chart of {p.Name}")).ToList();
    public static readonly IReadOnlyList<BillingNote> BillingNotes =
        Patients.Select(p => new BillingNote(700 + p.Id, p.HospitalId, p.Id, 1000m + p.Id + 0.55m, $"invoice {p.Id}")).ToList();

    private static List<Patient> BuildPatients()
    {
        var names = new[] { "Ada", "Brook", "Cyrus" };
        var list = new List<Patient>();
        var id = 101;
        foreach (var hospital in new[] { Paranoia, Malice })
            foreach (var ward in new[] { 10, 20 })
                foreach (var name in names)
                {
                    // One soft-deleted patient per hospital and ward 10: "Cyrus" was discharged and erased.
                    var deleted = ward == 10 && name == "Cyrus";
                    list.Add(new Patient(id, hospital, ward, $"{name} {(hospital == Paranoia ? (ward == 10 ? "North" : "South") : (ward == 10 ? "East" : "West"))}",
                        $"{hospital}{ward:D2}-{id:D3}-{(id * 7919) % 10000:D4}", deleted));
                    id++;
                }
        return list;
    }

    // A constant expression, not a field: the static initializers above run before any field declared here.
    private static string[] Statuses => new[] { "open", "admitted", "discharged" };

    private static List<Encounter> BuildEncounters()
    {
        var list = new List<Encounter>();
        foreach (var p in Patients)
        {
            list.Add(new Encounter(p.Id * 10, p.HospitalId, p.Id, Statuses[p.Id % 3], "triage"));
            if (p.Id % 2 == 0)
                list.Add(new Encounter(p.Id * 10 + 1, p.HospitalId, p.Id, Statuses[(p.Id + 1) % 3], "follow-up"));
        }
        // The hostile tenant's poisoned row: a Malice encounter on a Paranoia patient.
        list.Add(new Encounter(9002, Malice, 101, "open", "poison"));
        return list;
    }

    private static List<Prescription> BuildPrescriptions()
        => Patients.Select(p => new Prescription(300 + p.Id, p.HospitalId, p.Id,
            p.Id % 2 == 0 ? "morphine" : "aspirin", 1.25m + (p.Id % 4))).ToList();

    private static List<LabResult> BuildLabResults()
    {
        var list = new List<LabResult>();
        foreach (var p in Patients)
        {
            list.Add(new LabResult(p.Id * 10, p.HospitalId, p.Id, "glucose", 80m + p.Id % 17));
            list.Add(new LabResult(p.Id * 10 + 1, p.HospitalId, p.Id, "potassium", 3.5m + (p.Id % 5) / 10m));
        }
        list.Add(new LabResult(9003, Malice, 102, "poison", 0.001m));
        return list;
    }

    public static Staff StaffBySubject(string subject) => StaffRows.Single(s => s.Subject == subject);

    public static string Iso(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A caller of the scenario: their bearer token claims and the role set the oracle reasons with.</summary>
internal sealed record HospitalCaller(string Key, string Subject, int HospitalId, int? WardId, string[] Roles)
{
    public string Email => $"{Subject}@{(HospitalId == HospitalWorld.Paranoia ? "paranoia" : "malice")}.example";
    public bool Has(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
    public bool IsAdmin => Has("hospital_admin");
    public override string ToString() => Key;

    public static readonly HospitalCaller Doctor = new("doctor", "dr-house", HospitalWorld.Paranoia, 10, new[] { "doctor" });
    public static readonly HospitalCaller Nurse = new("nurse", "nurse-ratched", HospitalWorld.Paranoia, 10, new[] { "nurse" });
    public static readonly HospitalCaller Admin = new("admin", "admin-root", HospitalWorld.Paranoia, null, new[] { "hospital_admin" });
    public static readonly HospitalCaller Clerk = new("clerk", "clerk-bob", HospitalWorld.Paranoia, null, new[] { "billing_clerk" });
    /// <summary>Hospital 2's doctor AND administrator: every grant of its own tenant, none of hospital 1's.</summary>
    public static readonly HospitalCaller Attacker = new("attacker", "dr-evil", HospitalWorld.Malice, 10, new[] { "doctor", "hospital_admin" });

    public static readonly HospitalCaller[] All = { Doctor, Nurse, Admin, Clerk, Attacker };

    public static HospitalCaller ByKey(string key) => All.Single(c => c.Key == key);
}

/// <summary>
/// The oracle: from the seed records alone, which rows each caller sees in each table and which
/// columns come back masked. Every front door is compared against this, never against another door.
/// </summary>
internal static class HospitalOracle
{
    /// <summary>A table the oracle knows: its logical name, key column(s) and the readable rows per caller.</summary>
    public sealed record VisibleSet(bool Readable, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows);

    public static readonly string[] ReadTables =
        { "patients", "encounters", "prescriptions", "lab_results", "staff", "staff_assignments", "clinical_notes", "billing_notes" };

    /// <summary>The columns each table exposes to the oracle, in the order the doors are asked for them.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Columns = new Dictionary<string, string[]>
    {
        ["patients"] = new[] { "id", "hospital_id", "ward_id", "full_name", "ssn" },
        ["encounters"] = new[] { "id", "hospital_id", "patient_id", "status" },
        ["prescriptions"] = new[] { "id", "hospital_id", "patient_id", "drug", "dosage" },
        ["lab_results"] = new[] { "id", "hospital_id", "patient_id", "test_name" },
        ["staff"] = new[] { "id", "hospital_id", "login_subject", "permission_level" },
        ["staff_assignments"] = new[] { "hospital_id", "staff_id", "ward_id", "shift" },
        ["clinical_notes"] = new[] { "id", "hospital_id", "patient_id", "body" },
        ["billing_notes"] = new[] { "id", "hospital_id", "patient_id", "amount", "memo" },
    };

    public static VisibleSet Visible(string table, HospitalCaller caller)
    {
        var h = caller.HospitalId;
        IEnumerable<Dictionary<string, object?>> rows;
        switch (table)
        {
            case "patients":
                rows = HospitalWorld.Patients
                    .Where(p => p.HospitalId == h && !p.Deleted)
                    // policy-row-scope: ward_id = {ward_id}, for doctors only, and never for the admin role.
                    .Where(p => caller.IsAdmin || !caller.Has("doctor") || p.WardId == caller.WardId)
                    .Select(p => Row(("id", p.Id), ("hospital_id", p.HospitalId), ("ward_id", p.WardId), ("full_name", p.Name),
                        // policy-read-deny: ssn (deny-mode null) for nurses and billing clerks.
                        ("ssn", caller.Has("nurse") || caller.Has("billing_clerk") ? null : p.Ssn)));
                break;
            case "encounters":
                rows = HospitalWorld.Encounters.Where(e => e.HospitalId == h)
                    .Select(e => Row(("id", e.Id), ("hospital_id", e.HospitalId), ("patient_id", e.PatientId), ("status", e.Status)));
                break;
            case "prescriptions":
                if (caller.Has("billing_clerk") && !caller.IsAdmin) return Denied;
                rows = HospitalWorld.Prescriptions.Where(r => r.HospitalId == h)
                    .Select(r => Row(("id", r.Id), ("hospital_id", r.HospitalId), ("patient_id", r.PatientId), ("drug", r.Drug), ("dosage", r.Dosage)));
                break;
            case "lab_results":
                if (caller.Has("billing_clerk") && !caller.IsAdmin) return Denied;
                rows = HospitalWorld.LabResults.Where(r => r.HospitalId == h)
                    .Select(r => Row(("id", r.Id), ("hospital_id", r.HospitalId), ("patient_id", r.PatientId), ("test_name", r.Test)));
                break;
            case "staff":
                rows = HospitalWorld.StaffRows.Where(s => s.HospitalId == h)
                    .Select(s => Row(("id", s.Id), ("hospital_id", s.HospitalId), ("login_subject", s.Subject), ("permission_level", s.PermissionLevel)));
                break;
            case "staff_assignments":
                rows = HospitalWorld.Assignments.Where(a => a.HospitalId == h)
                    .Select(a => Row(("hospital_id", a.HospitalId), ("staff_id", a.StaffId), ("ward_id", a.WardId), ("shift", a.Shift)));
                break;
            case "clinical_notes":
                if (caller.Has("billing_clerk") && !caller.IsAdmin) return Denied;
                rows = HospitalWorld.ClinicalNotes.Where(n => n.HospitalId == h)
                    .Select(n => Row(("id", n.Id), ("hospital_id", n.HospitalId), ("patient_id", n.PatientId), ("body", n.Body)));
                break;
            case "billing_notes":
                if (caller.Has("nurse") && !caller.IsAdmin) return Denied;
                rows = HospitalWorld.BillingNotes.Where(n => n.HospitalId == h)
                    .Select(n => Row(("id", n.Id), ("hospital_id", n.HospitalId), ("patient_id", n.PatientId),
                        // read-requires: billing.amounts on the money column (masked to null).
                        ("amount", caller.Has("billing_clerk") || caller.IsAdmin ? n.Amount : null), ("memo", n.Memo)));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(table), table, null);
        }
        return new VisibleSet(true, rows.ToList());
    }

    private static readonly VisibleSet Denied = new(false, Array.Empty<IReadOnlyDictionary<string, object?>>());

    private static Dictionary<string, object?> Row(params (string Column, object? Value)[] values)
        => values.ToDictionary(v => v.Column, v => v.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>Canonical text of one row, columns in oracle order, values culture-free.</summary>
    public static string Canon(string table, IReadOnlyDictionary<string, object?> row)
        => string.Join("|", Columns[table].Select(c => $"{c}={CanonValue(Lookup(row, c))}"));

    public static object? Lookup(IReadOnlyDictionary<string, object?> row, string column)
    {
        foreach (var kv in row)
            if (string.Equals(kv.Key, column, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        throw new KeyNotFoundException($"column '{column}' missing from row: {string.Join(",", row.Keys)}");
    }

    /// <summary>
    /// One spelling per value whatever the wire carried it as: numbers drop trailing zeros
    /// (a DECIMAL(10,2) <c>2.25</c> and a JSON <c>2.25</c> agree), strings stay verbatim, null is <c>∅</c>.
    /// </summary>
    public static string CanonValue(object? value) => value switch
    {
        null => "∅",
        DBNull => "∅",
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Null } => "∅",
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } j => Number(j.GetDecimal()),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } j => NumberOrText(j.GetString()!),
        System.Text.Json.JsonElement j => j.GetRawText(),
        decimal d => Number(d),
        double d => Number((decimal)d),
        float f => Number((decimal)f),
        int or long or short or byte or sbyte or uint or ulong or ushort => Number(Convert.ToDecimal(value, CultureInfo.InvariantCulture)),
        string s => NumberOrText(s),
        _ => NumberOrText(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "∅"),
    };

    private static string NumberOrText(string s)
        => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && !s.Contains('-', StringComparison.Ordinal)
            ? Number(d) : s;

    private static string Number(decimal d) => d.ToString("0.############", CultureInfo.InvariantCulture);

    public static IReadOnlyList<string> CanonSet(string table, IEnumerable<IReadOnlyDictionary<string, object?>> rows)
        => rows.Select(r => Canon(table, r)).OrderBy(s => s, StringComparer.Ordinal).ToList();
}
