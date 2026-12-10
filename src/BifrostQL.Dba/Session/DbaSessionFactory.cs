using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Plans;
using BifrostQL.Dba.Recording;

namespace BifrostQL.Dba.Session;

/// <summary>
/// Builds each bridge call's <see cref="DbaSession"/> from the active connection (spec 3.2). The
/// capabilities are probed once per connection identity (the <c>ActiveConnection</c> instance)
/// and cached until <see cref="Invalidate"/> (every activation) or a refresh; a probe that throws
/// is not cached, so the next call probes again.
/// </summary>
public sealed class DbaSessionFactory
{
    private readonly Func<BifrostDbProvider, DbaProvider> _providers;
    private readonly DbaSessionServices _services;
    private readonly Lock _gate = new();
    private (object Key, Task<DbaCapabilities> Probe)? _cached;

    public DbaSessionFactory(DbaRecorderRegistry registry, Func<BifrostDbProvider, DbaProvider>? providers = null)
    {
        _providers = providers ?? DbaProviders.For;
        _services = new DbaSessionServices(new DbaPlanSource(), new DbaWorkloadSource(registry));
    }

    /// <summary>Test-only: run on every connection a session opens (a low-privilege principal).</summary>
    internal Func<DbConnection, CancellationToken, Task>? AfterOpen { get; set; }

    /// <summary>
    /// A session for <paramref name="connectionKey"/>'s connection with
    /// <paramref name="timeoutSeconds"/> as its command timeout. <paramref name="refresh"/>
    /// re-probes the capabilities.
    /// </summary>
    public async Task<DbaSession> CreateAsync(
        object connectionKey, string connectionString, BifrostDbProvider engine, int timeoutSeconds, bool refresh, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectionKey);
        var provider = _providers(engine);
        var bare = new DbaSession(
            provider, DbaSession.Stamp(engine, connectionString), DbaCapabilities.Unprobed(engine), connectionKey,
            timeoutSeconds, _services, AfterOpen);

        Task<DbaCapabilities> probe;
        lock (_gate)
        {
            if (!refresh && _cached is { } hit && ReferenceEquals(hit.Key, connectionKey) && !hit.Probe.IsFaulted && !hit.Probe.IsCanceled)
            {
                probe = hit.Probe;
            }
            else
            {
                // The probe runs on its own token: a cancelled first caller must not poison the
                // cache for the callers sharing it. Its own command timeout bounds it.
                probe = provider.Probe.ProbeAsync(bare.WithTimeout(15), CancellationToken.None);
                _cached = (connectionKey, probe);
            }
        }

        DbaCapabilities capabilities;
        try
        {
            capabilities = await probe.WaitAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (_cached is { } c && ReferenceEquals(c.Probe, probe))
                    _cached = null;
            }
            throw;
        }
        return bare.WithCapabilities(capabilities);
    }

    /// <summary>Forgets the cached capabilities (a connection change).</summary>
    public void Invalidate()
    {
        lock (_gate)
            _cached = null;
    }
}
