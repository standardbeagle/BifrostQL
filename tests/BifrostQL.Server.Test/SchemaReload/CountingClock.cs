using Microsoft.Extensions.Time.Testing;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// A fake clock that counts the timers armed on it, so a test advances only once the code under
/// test is waiting on it. A wall-clock pause before the advance is not enough: on a loaded box
/// the waiter may arm its timer after the advance, due a whole wait after the advanced clock, so
/// the next advance never fires it.
/// </summary>
internal sealed class CountingClock : FakeTimeProvider
{
    private int _timers;
    public int Timers => Volatile.Read(ref _timers);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Count only after the timer is registered with its due time. Counted first, a test
        // could see the count, Advance, and only then have the timer register.
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _timers);
        return timer;
    }
}
