using BifrostQL.Server.SchemaReload;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// Wraps the production <see cref="IBifrostSchemaReloader"/> (the HTTP trigger, the NOTIFY
/// listener and host code all resolve it) and counts reload requests as they reach it. The
/// production reloader joins its coalescer synchronously inside <c>ReloadAsync</c>, so once
/// <see cref="WaitForRequestsAsync"/> completes every counted request has joined: a barrier for
/// "all twenty triggers are in" with no sleep.
/// </summary>
internal sealed class CountingReloader : IBifrostSchemaReloader
{
    private readonly IBifrostSchemaReloader _inner;
    private readonly object _gate = new();
    private readonly List<(int Target, TaskCompletionSource Done)> _waiters = new();
    private int _requests;

    public CountingReloader(IBifrostSchemaReloader inner) => _inner = inner;

    public int Requests => Volatile.Read(ref _requests);

    public Task<SchemaReloadResult> ReloadAsync(string? endpoint = null, CancellationToken cancellationToken = default)
    {
        var task = _inner.ReloadAsync(endpoint, cancellationToken);
        lock (_gate)
        {
            _requests++;
            foreach (var w in _waiters.Where(w => _requests >= w.Target).ToList())
            {
                w.Done.TrySetResult();
                _waiters.Remove(w);
            }
        }
        return task;
    }

    /// <summary>Completes once <paramref name="count"/> reload requests in total have joined the reloader.</summary>
    public Task WaitForRequestsAsync(int count)
    {
        lock (_gate)
        {
            if (_requests >= count)
                return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, done));
            return done.Task;
        }
    }

    /// <summary>Replaces the registered reloader with one wrapped in a counter.</summary>
    public static void Decorate(IServiceCollection services)
    {
        var original = services.Single(d => d.ServiceType == typeof(IBifrostSchemaReloader));
        services.Remove(original);
        services.AddSingleton(sp => new CountingReloader((IBifrostSchemaReloader)original.ImplementationFactory!(sp)));
        services.AddSingleton<IBifrostSchemaReloader>(sp => sp.GetRequiredService<CountingReloader>());
    }
}
