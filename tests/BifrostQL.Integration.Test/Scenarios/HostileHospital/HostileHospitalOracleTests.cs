using FluentAssertions;
using FluentAssertions.Execution;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>
/// The oracle sweep: every caller reads every table through every front door on every engine, and
/// gets exactly the rows <see cref="HospitalOracle"/> computes from the seed, no more and no fewer,
/// with the same columns masked. A table the oracle denies must be refused, not served empty.
/// </summary>
[Collection(HostileHospitalCollection.Name)]
[Trait("Category", "Scenario")]
public sealed class HostileHospitalOracleTests
{
    private readonly HospitalReadHosts _hosts;

    public HostileHospitalOracleTests(HospitalReadHosts hosts) => _hosts = hosts;

    public static IEnumerable<object[]> Cases() => HospitalData.EngineDoors();

    [SkippableTheory]
    [MemberData(nameof(Cases))]
    public async Task EveryCaller_SeesExactlyTheOracleSet_OnEveryTable(HospitalEngine engine, Door door)
    {
        Skip.IfNot(HospitalHost.Available(engine), HospitalHost.SkipReason(engine));
        var (_, doors) = await _hosts.GetAsync(engine);

        using var scope = new AssertionScope();
        foreach (var caller in HospitalCaller.All)
            foreach (var table in HospitalOracle.ReadTables)
            {
                var expected = HospitalOracle.Visible(table, caller);
                var actual = await doors.ReadAsync(door, caller, table);
                var because = $"{door} on {engine}: {caller} reading {table}";
                if (!expected.Readable)
                {
                    actual.Denied.Should().BeTrue(because + " is refused by policy");
                    continue;
                }
                actual.Denied.Should().BeFalse(because + $" is allowed ({actual.Detail})");
                HospitalOracle.CanonSet(table, actual.Rows).Should().Equal(HospitalOracle.CanonSet(table, expected.Rows), because);
            }
    }

    /// <summary>
    /// The negative half, stated on its own: not one row of St. Paranoia reaches the attacker,
    /// whatever door, whatever table, even though the attacker administers their own hospital and
    /// (on the user-context-function engines) presents a token claiming hospital 1.
    /// </summary>
    [SkippableTheory]
    [MemberData(nameof(Cases))]
    public async Task TheAttacker_ReceivesNoRowOfTheVictimHospital(HospitalEngine engine, Door door)
    {
        Skip.IfNot(HospitalHost.Available(engine), HospitalHost.SkipReason(engine));
        var (_, doors) = await _hosts.GetAsync(engine);

        using var scope = new AssertionScope();
        var served = 0;
        foreach (var table in HospitalOracle.ReadTables)
        {
            var actual = await doors.ReadAsync(door, HospitalCaller.Attacker, table);
            actual.Denied.Should().BeFalse($"the attacker administers hospital 2 and may read {table} there");
            served += actual.Rows.Count;
            actual.Rows.Select(r => HospitalOracle.CanonValue(HospitalOracle.Lookup(r, "hospital_id")))
                .Should().AllBe("2", $"{door} on {engine}: {table} carries only Mercy Malice rows");
        }
        served.Should().BeGreaterThan(30, "the control: the attacker's own hospital is served in full");
    }
}
