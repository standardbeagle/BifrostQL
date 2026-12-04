using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.TestDb;

/// <summary>Create-time options for <see cref="TestDatabases.CreateAsync"/>.</summary>
public sealed class TestDatabaseOptions
{
    /// <summary>
    /// Raw SQL appended to <c>CREATE DATABASE &lt;name&gt;</c>, for a test that needs a create
    /// option: <c>COLLATE Latin1_General_CI_AI</c> (SQL Server), <c>OWNER some_role</c>
    /// (Postgres), <c>CHARACTER SET ...</c> (MySQL). Test-authored text only.
    /// </summary>
    public string? CreateClause { get; init; }
}

/// <summary>
/// The one way a test gets its own SQL Server, Postgres or MySQL database:
/// <code>await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "write-scope");</code>
/// <list type="bullet">
/// <item>The server comes from <c>BIFROST_TEST_SQLSERVER</c> / <c>BIFROST_TEST_POSTGRES</c> /
/// <c>BIFROST_TEST_MYSQL</c> (local runs: docker-compose.test.yml via local-databases.runsettings).
/// When it is unset, <see cref="CreateAsync"/> throws <see cref="InvalidOperationException"/>
/// with <see cref="NotConfiguredReason"/>; check <see cref="IsConfigured"/> to skip instead.</item>
/// <item>The name is a <see cref="TestDatabaseName"/>.</item>
/// <item>Disposing it drops it when the tests in its scope passed and keeps it when one failed
/// (<see cref="TestOutcomeTracker"/>); <c>BIFROST_KEEP_TEST_DBS=1</c> keeps every one.</item>
/// <item>Before the first database a process creates on an engine, stale ones on that server
/// are swept (<see cref="StaleDatabaseSweep"/>).</item>
/// </list>
/// The test assembly must register <see cref="OutcomeTrackingTestFramework"/>.
/// </summary>
public static class TestDatabases
{
    public const string KeepVariable = "BIFROST_KEEP_TEST_DBS";

    private static readonly ConcurrentDictionary<(TestEngine, string), Lazy<Task>> Sweeps = new();

    public static string EnvironmentVariable(TestEngine engine) => engine switch
    {
        TestEngine.SqlServer => "BIFROST_TEST_SQLSERVER",
        TestEngine.Postgres => "BIFROST_TEST_POSTGRES",
        TestEngine.MySql => "BIFROST_TEST_MYSQL",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null),
    };

    /// <summary>The server-level connection string, or null when the engine is not configured.</summary>
    public static string? MasterConnectionString(TestEngine engine)
        => Environment.GetEnvironmentVariable(EnvironmentVariable(engine)) is { Length: > 0 } value ? value : null;

    public static bool IsConfigured(TestEngine engine) => MasterConnectionString(engine) is not null;

    /// <summary>The skip reason when <paramref name="engine"/> is not configured.</summary>
    public static string NotConfiguredReason(TestEngine engine) => $"{EnvironmentVariable(engine)} environment variable not set";

    /// <summary>
    /// Creates a database for <paramref name="purpose"/> (a few words; it is reduced to
    /// <c>[a-z0-9_]</c> and shortened) on <paramref name="engine"/>.
    /// </summary>
    public static async Task<TestDatabase> CreateAsync(TestEngine engine, string purpose, TestDatabaseOptions? options = null)
    {
        var tracker = TestOutcomeTracker.Active ?? throw new InvalidOperationException(
            "TestDatabases needs the outcome-tracking test framework. Add to the test assembly: " +
            "[assembly: Xunit.TestFramework(OutcomeTrackingTestFramework.TypeName, OutcomeTrackingTestFramework.AssemblyName)]");
        return await CreateAsync(tracker, engine, purpose, options);
    }

    /// <summary><see cref="CreateAsync(TestEngine, string, TestDatabaseOptions?)"/> against an explicit tracker (infrastructure tests).</summary>
    internal static async Task<TestDatabase> CreateAsync(TestOutcomeTracker tracker, TestEngine engine, string purpose, TestDatabaseOptions? options)
    {
        var master = MasterConnectionString(engine) ?? throw new InvalidOperationException(NotConfiguredReason(engine));
        await EnsureSweptAsync(tracker, engine, master);

        var name = TestDatabaseName.New(purpose).ToString();
        var database = new TestDatabase(tracker, engine, name, master, tracker.CurrentScope);
        await using (var conn = OpenMaster(engine, master))
        {
            await conn.OpenAsync();
            await using var create = conn.CreateCommand();
            create.CommandText = $"CREATE DATABASE {Quote(engine, name)}{(options?.CreateClause is { Length: > 0 } clause ? " " + clause : "")}";
            await create.ExecuteNonQueryAsync();
            // From here the database exists: the tracker owns it even if the settings fail, so a
            // failed create is kept with the failing test like any other.
            tracker.Register(database);
            foreach (var statement in SettingsSql(engine, name))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = statement;
                await cmd.ExecuteNonQueryAsync();
            }
        }
        return database;
    }

    /// <summary>The per-database settings applied right after CREATE DATABASE (none yet).</summary>
    public static IReadOnlyList<string> SettingsSql(TestEngine engine, string name) => [];

    private static Task EnsureSweptAsync(TestOutcomeTracker tracker, TestEngine engine, string master)
        => Sweeps.GetOrAdd((engine, master), _ => new Lazy<Task>(() => SweepAsync(tracker, engine, master))).Value;

    private static async Task SweepAsync(TestOutcomeTracker tracker, TestEngine engine, string master)
    {
        try
        {
            var result = await StaleDatabaseSweep.RunAsync(engine, master, StaleDatabasePolicy.FromEnvironment(),
                DateTime.UtcNow, StaleDatabasePolicy.IsOwnerAlive);
            foreach (var (name, error) in result.Failed)
                tracker.ReportError(new InvalidOperationException($"The stale-database sweep could not drop {engine} database {name}.", error));
        }
        catch (Exception error)
        {
            // A sweep that cannot even list is reported at the end of the run; the create that
            // follows fails on its own if the server is really down.
            TestDatabaseLog.Write($"sweep: {engine} sweep failed: {error.Message}");
            tracker.ReportError(new InvalidOperationException($"The {engine} stale-database sweep failed.", error));
        }
    }

    private static DbConnection OpenMaster(TestEngine engine, string master) => engine switch
    {
        TestEngine.SqlServer => new SqlConnection(master),
        TestEngine.Postgres => new NpgsqlConnection(master),
        _ => new MySqlConnection(master),
    };

    private static string Quote(TestEngine engine, string name) => engine switch
    {
        TestEngine.SqlServer => $"[{name}]",
        TestEngine.Postgres => $"\"{name}\"",
        _ => $"`{name}`",
    };
}
