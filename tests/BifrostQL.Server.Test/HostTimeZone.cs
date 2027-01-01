using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// Runs a fact as if the host were in <see cref="Zone"/>, whatever zone the machine is in, and
/// restores the machine's own zone on dispose. The zone is process-wide, so every class that uses
/// it joins <see cref="HostTimeZoneCollection"/>.
/// </summary>
internal sealed class HostTimeZone : IDisposable
{
    /// <summary>Six hours behind UTC in winter, so a value shifted by the host's zone never looks right.</summary>
    public const string Zone = "America/Chicago";

    private readonly string? _previous = Environment.GetEnvironmentVariable("TZ");

    private HostTimeZone(string zone)
    {
        Environment.SetEnvironmentVariable("TZ", zone);
        TimeZoneInfo.ClearCachedData();
    }

    public static HostTimeZone Chicago()
    {
        var zone = new HostTimeZone(Zone);
        if (TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 3, 1)) == TimeSpan.FromHours(-6))
            return zone;
        zone.Dispose();
        // Windows takes its zone from the system and ignores TZ.
        Assert.Skip("this platform does not take its time zone from TZ");
        throw new InvalidOperationException("unreachable");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TZ", _previous);
        TimeZoneInfo.ClearCachedData();
    }
}

/// <summary>Facts that set the process's time zone. xUnit runs no other collection beside them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostTimeZoneCollection
{
    public const string Name = "Host time zone override";
}
