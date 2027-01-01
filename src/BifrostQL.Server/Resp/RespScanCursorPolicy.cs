namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// The lifetime of a SCAN cursor and the clock it is measured on, resolved once per front door.
    /// The positions the cursors name are per connection (<see cref="RespScanCursors"/>).
    /// </summary>
    internal sealed class RespScanCursorPolicy
    {
        public TimeSpan Ttl { get; }
        public Func<DateTimeOffset> Clock { get; }

        public RespScanCursorPolicy(TimeSpan ttl, Func<DateTimeOffset>? clock = null)
        {
            Ttl = ttl;
            Clock = clock ?? (() => DateTimeOffset.UtcNow);
        }
    }
}
