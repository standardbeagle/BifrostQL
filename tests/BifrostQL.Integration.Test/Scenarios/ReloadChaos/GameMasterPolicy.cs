using BifrostQL.Core.Model;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// The game master's runtime policy, served as an <see cref="IMetadataSource"/> that the test
/// changes between reloads. A reload reads it first (before the schema read), so it is also the
/// scenario's deterministic hook into a running reload: <see cref="HoldNextLoad"/> parks the next
/// load until released, and <see cref="FailNextLoad"/> makes it throw.
/// </summary>
internal sealed class GameMasterPolicy : IMetadataSource
{
    private readonly object _gate = new();
    private readonly string _schema;
    private int _loads;
    private TaskCompletionSource? _parked;
    private TaskCompletionSource? _release;
    private bool _failNext;

    public GameMasterPolicy(string schema) => _schema = schema;

    public int Priority => 100;

    /// <summary>players, inventories and chat_log carry <c>tenant-filter: world_id</c>.</summary>
    public bool TenantFiltered { get; set; }

    /// <summary>players.secret_token is read-denied to everyone but the game master.</summary>
    public bool DenySecretToken { get; set; }

    /// <summary>chat_log carries <c>grpc-write: enabled</c>.</summary>
    public bool ChatGrpcWritable { get; set; } = true;

    /// <summary>Puts <c>schema-reload-channel</c> on <c>:root</c> (refused at model load off Postgres).</summary>
    public string? ReloadChannel { get; set; }

    /// <summary>How many times a model load (first load or reload) read this source.</summary>
    public int Loads => Volatile.Read(ref _loads);

    /// <summary>
    /// Parks the next load inside <see cref="LoadTableMetadataAsync"/>. The returned task
    /// completes when a load is parked; call <see cref="Release"/> to let it go on.
    /// </summary>
    public Task HoldNextLoad()
    {
        lock (_gate)
        {
            _parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _armed = true;
            return _parked.Task;
        }
    }

    private bool _armed;

    public void Release()
    {
        lock (_gate)
            _release?.TrySetResult();
    }

    /// <summary>The next load throws, as a schema read that collided with DDL would.</summary>
    public void FailNextLoad()
    {
        lock (_gate)
            _failNext = true;
    }

    public async Task<IDictionary<string, IDictionary<string, object?>>> LoadTableMetadataAsync()
    {
        Interlocked.Increment(ref _loads);
        Task? wait = null;
        bool fail;
        lock (_gate)
        {
            if (_armed)
            {
                _armed = false;
                _parked!.TrySetResult();
                wait = _release!.Task;
            }
            fail = _failNext;
            _failNext = false;
        }
        if (wait is not null)
            await wait.ConfigureAwait(false);
        if (fail)
            throw new InvalidOperationException("injected: the game master's policy store is unreachable");
        return Snapshot();
    }

    private IDictionary<string, IDictionary<string, object?>> Snapshot()
    {
        var result = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        IDictionary<string, object?> Table(string name)
        {
            var key = $"{_schema}.{name}";
            if (!result.TryGetValue(key, out var meta))
                result[key] = meta = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            return meta;
        }

        if (TenantFiltered)
            foreach (var table in new[] { "players", "inventories", "chat_log" })
                Table(table)["tenant-filter"] = "world_id";
        if (DenySecretToken)
        {
            Table("players")["policy-actions"] = "read,create,update,delete";
            Table("players")["policy-read-deny"] = "secret_token";
        }
        if (ChatGrpcWritable)
            Table("chat_log")["grpc-write"] = "enabled";
        if (ReloadChannel is not null)
            result[":root"] = new Dictionary<string, object?> { ["schema-reload-channel"] = ReloadChannel };
        return result;
    }
}
