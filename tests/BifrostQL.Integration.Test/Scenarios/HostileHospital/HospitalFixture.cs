using System.Collections.Concurrent;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>
/// One read-only HostileHospital deployment per engine, shared by every read test in the
/// collection and started on first use. Read tests never write, so the seed stays exactly what the
/// oracle computes from. Write attacks get their own deployment per test (<see cref="HospitalHost.StartAsync"/>).
/// </summary>
public sealed class HospitalReadHosts : IAsyncDisposable
{
    private readonly ConcurrentDictionary<HospitalEngine, Lazy<Task<(HospitalHost Host, HospitalDoors Doors)>>> _hosts = new();

    internal Task<(HospitalHost Host, HospitalDoors Doors)> GetAsync(HospitalEngine engine)
        => _hosts.GetOrAdd(engine, e => new Lazy<Task<(HospitalHost, HospitalDoors)>>(async () =>
        {
            var host = await HospitalHost.StartAsync(e, "reads");
            return (host, new HospitalDoors(host));
        })).Value;

    public async ValueTask DisposeAsync()
    {
        foreach (var lazy in _hosts.Values)
        {
            if (!lazy.IsValueCreated) continue;
            try
            {
                var (host, doors) = await lazy.Value;
                await doors.DisposeAsync();
                await host.DisposeAsync();
            }
            catch
            {
                // A host that failed to start already reported its failure to the test that asked for it.
            }
        }
    }
}

[CollectionDefinition(Name)]
public sealed class HostileHospitalCollection : ICollectionFixture<HospitalReadHosts>
{
    public const string Name = "HostileHospital";
}

internal static class HospitalData
{
    public static readonly HospitalEngine[] Engines =
        { HospitalEngine.Sqlite, HospitalEngine.Postgres, HospitalEngine.SqlServer, HospitalEngine.MySql };

    public static readonly Door[] Doors = Enum.GetValues<Door>();

    public static IEnumerable<object[]> EngineDoors()
        => from e in Engines from d in Doors select new object[] { e, d };

    public static IEnumerable<object[]> EnginesOnly() => Engines.Select(e => new object[] { e });
}
