using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;

namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// Parks one read at <see cref="QueryPhase.BeforeExecute"/>: the request has resolved its model
/// and built its SQL, and is about to reach the database. The test then swaps a new model in
/// underneath it and releases it, forcing the "reload lands mid-request" interleaving.
/// </summary>
internal sealed class RequestGate : IQueryObserver
{
    private readonly object _gate = new();
    private Func<QueryObserverContext, bool>? _match;
    private TaskCompletionSource<IDbModel>? _entered;
    private TaskCompletionSource? _release;

    public QueryPhase[] Phases { get; } = { QueryPhase.BeforeExecute };

    /// <summary>Arms the gate for the next read matching <paramref name="match"/>; completes with the model it runs on.</summary>
    public Task<IDbModel> Arm(Func<QueryObserverContext, bool> match)
    {
        lock (_gate)
        {
            _match = match;
            _entered = new TaskCompletionSource<IDbModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _entered.Task;
        }
    }

    public void Release()
    {
        lock (_gate)
            _release?.TrySetResult();
    }

    public static bool IsUser(QueryObserverContext context, string user, string table)
        => context.UserContext.TryGetValue("user_id", out var id) && Equals(id?.ToString(), user)
           && string.Equals(context.Table.DbName, table, StringComparison.OrdinalIgnoreCase);

    public async ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
    {
        Task? wait = null;
        lock (_gate)
        {
            if (_match is not null && _match(context))
            {
                _match = null;
                _entered!.TrySetResult(context.Model);
                wait = _release!.Task;
            }
        }
        if (wait is not null)
            await wait.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
    }
}
