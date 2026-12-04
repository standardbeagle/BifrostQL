using System.Diagnostics;
using System.Globalization;

namespace BifrostQL.TestDb;

/// <summary>What the sweep does with one database, and why.</summary>
public sealed record StaleVerdict(bool Drop, string Reason)
{
    public static StaleVerdict Keep(string reason) => new(false, reason);
    public static StaleVerdict DropIt(string reason) => new(true, reason);
}

/// <summary>
/// Decides which databases the stale-database sweep drops. Pure: the clock and the owner
/// liveness probe are passed in, so every branch is a unit fact.
/// <list type="bullet">
/// <item>A name that is neither ours (<see cref="TestDatabaseName.TryParse"/>) nor an exact
/// legacy name is never touched: <c>bifrost_ci</c>, system databases, other projects.</item>
/// <item>Ours, older than <see cref="HardLimit"/>: dropped whatever the owner state. That covers
/// pid reuse and databases kept after a failure.</item>
/// <item>Ours, created on this machine, owner process gone, older than <see cref="Grace"/>:
/// dropped. The grace period absorbs pid reuse races and clock skew.</item>
/// <item>Ours with a live owner, or from another machine: kept until the hard limit. A
/// concurrent run in another worktree is a live owner, so its databases are never dropped.</item>
/// <item>Legacy (no owner recorded): dropped once the server says it is older than
/// <see cref="LegacyGrace"/>. Old-code runs in other worktrees still create these, and nothing
/// says whether that run is alive, so the grace is longer than for an owned name.</item>
/// </list>
/// </summary>
public sealed class StaleDatabasePolicy
{
    public const string GraceVariable = "BIFROST_TEST_DB_GRACE_MINUTES";
    public const string HardLimitVariable = "BIFROST_TEST_DB_MAX_AGE_HOURS";
    public const string LegacyGraceVariable = "BIFROST_TEST_DB_LEGACY_GRACE_MINUTES";

    public TimeSpan Grace { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan HardLimit { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan LegacyGrace { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>The defaults, overridden by the environment variables named above.</summary>
    public static StaleDatabasePolicy FromEnvironment() => new()
    {
        Grace = Read(GraceVariable, TimeSpan.FromMinutes, TimeSpan.FromMinutes(10)),
        HardLimit = Read(HardLimitVariable, TimeSpan.FromHours, TimeSpan.FromHours(24)),
        LegacyGrace = Read(LegacyGraceVariable, TimeSpan.FromMinutes, TimeSpan.FromMinutes(60)),
    };

    /// <param name="name">The database name as the server lists it.</param>
    /// <param name="engine">The engine it lives on (legacy Postgres names may be truncated).</param>
    /// <param name="nowUtc">The current time on this machine.</param>
    /// <param name="serverAge">For legacy names: the age the server reports, or null when it cannot tell.</param>
    /// <param name="ownerAlive">Whether a process with this pid on this machine owns a database created at the given time.</param>
    public StaleVerdict Decide(string name, TestEngine engine, DateTime nowUtc, TimeSpan? serverAge,
        Func<int, DateTime, bool> ownerAlive)
    {
        if (TestDatabaseName.TryParse(name, out var parsed))
        {
            var age = nowUtc - parsed.CreatedUtc;
            if (age >= HardLimit)
                return StaleVerdict.DropIt($"older than the {Format(HardLimit)} hard limit (age {Format(age)})");
            if (parsed.Host != TestDatabaseName.ThisHost)
                return StaleVerdict.Keep("created on another machine; only the hard limit applies");
            if (ownerAlive(parsed.ProcessId, parsed.CreatedUtc))
                return StaleVerdict.Keep($"owner process {parsed.ProcessId} is alive");
            if (age < Grace)
                return StaleVerdict.Keep($"owner process {parsed.ProcessId} is gone but the database is inside the {Format(Grace)} grace period");
            return StaleVerdict.DropIt($"owner process {parsed.ProcessId} is gone (age {Format(age)})");
        }

        if (TestDatabaseName.TryParseLegacy(name, engine))
        {
            if (serverAge is null)
                return StaleVerdict.Keep("legacy name, but the server does not report its age");
            if (serverAge.Value < LegacyGrace)
                return StaleVerdict.Keep($"legacy name inside the {Format(LegacyGrace)} legacy grace period");
            return StaleVerdict.DropIt($"legacy name (age {Format(serverAge.Value)})");
        }

        return StaleVerdict.Keep("not a test database name");
    }

    /// <summary>
    /// The production liveness probe: a process with <paramref name="pid"/> exists on this
    /// machine and started no later than the database was created (one minute of slack for
    /// the second-resolution name). A process that started after the database is a reused pid.
    /// </summary>
    public static bool IsOwnerAlive(int pid, DateTime createdUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
                return false;
            return process.StartTime.ToUniversalTime() <= createdUtc.AddMinutes(1);
        }
        catch (ArgumentException)
        {
            return false; // no process with that id
        }
        catch (InvalidOperationException)
        {
            return false; // exited between lookup and inspection
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true; // exists but not inspectable: treat as alive, the hard limit still applies
        }
    }

    private static TimeSpan Read(string variable, Func<double, TimeSpan> unit, TimeSpan fallback)
    {
        var text = Environment.GetEnvironmentVariable(variable);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? unit(value)
            : fallback;
    }

    private static string Format(TimeSpan span)
        => span.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalHours:0.#}h")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalMinutes:0.#}m");
}
